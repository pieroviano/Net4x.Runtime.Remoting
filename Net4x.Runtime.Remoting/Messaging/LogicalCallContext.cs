using System.Collections;
using System.Collections.Generic;
using System.Runtime.Serialization;
using System.Threading;

namespace System.Runtime.Remoting.Messaging
{
    /// <summary>
    /// The set of call-context entries that travel with a remoting message. Only entries implementing
    /// <see cref="ILogicalThreadAffinative"/> are carried across the wire, matching .NET Framework.
    /// </summary>
    [Serializable]
    public sealed class LogicalCallContext : ISerializable
    {
        private Dictionary<string, object?>? _data;

        public LogicalCallContext() { }

        private LogicalCallContext(SerializationInfo info, StreamingContext context)
        {
            var keys = (string[]?)info.GetValue("k", typeof(string[]));
            var values = (object?[]?)info.GetValue("v", typeof(object[]));
            if (keys == null || values == null) return;
            _data = new Dictionary<string, object?>(keys.Length, StringComparer.Ordinal);
            for (var i = 0; i < keys.Length && i < values.Length; i++)
                _data[keys[i]] = values[i];
        }

        public bool HasInfo => _data != null && _data.Count > 0;

        public void SetData(string name, object? data)
        {
            _data ??= new Dictionary<string, object?>(StringComparer.Ordinal);
            _data[name] = data;
        }

        public object? GetData(string name)
            => _data != null && _data.TryGetValue(name, out var v) ? v : null;

        public void FreeNamedDataSlot(string name) => _data?.Remove(name);

        public LogicalCallContext Clone()
        {
            var clone = new LogicalCallContext();
            if (_data != null) clone._data = new Dictionary<string, object?>(_data, StringComparer.Ordinal);
            return clone;
        }

        internal IEnumerable<KeyValuePair<string, object?>> Entries
            => (IEnumerable<KeyValuePair<string, object?>>?)_data ?? Array.Empty<KeyValuePair<string, object?>>();

        public void GetObjectData(SerializationInfo info, StreamingContext context)
        {
            if (_data == null || _data.Count == 0)
            {
                info.AddValue("k", Array.Empty<string>(), typeof(string[]));
                info.AddValue("v", Array.Empty<object>(), typeof(object[]));
                return;
            }

            var keys = new string[_data.Count];
            var values = new object?[_data.Count];
            var i = 0;
            foreach (var kv in _data) { keys[i] = kv.Key; values[i] = kv.Value; i++; }
            info.AddValue("k", keys, typeof(string[]));
            info.AddValue("v", values, typeof(object[]));
        }
    }

    /// <summary>
    /// Ambient per-call state. <c>LogicalGetData</c>/<c>LogicalSetData</c> flow with async control flow
    /// (over <see cref="AsyncLocal{T}"/>) and across remoting calls; <c>GetData</c>/<c>SetData</c> are
    /// thread-affine and stay local, as on .NET Framework.
    /// </summary>
    public static class CallContext
    {
        private static readonly AsyncLocal<Dictionary<string, object?>?> LogicalData = new();
        private static readonly ThreadLocal<Dictionary<string, object?>> ThreadData =
            new(() => new Dictionary<string, object?>(StringComparer.Ordinal));

        /// <summary>In-process only; never serialized.</summary>
        public static object? HostContext { get; set; }

        public static void LogicalSetData(string name, object? data)
        {
            // AsyncLocal values must be replaced, not mutated: mutating the shared dictionary would
            // leak writes back into the caller's context instead of staying in this async branch.
            var current = LogicalData.Value;
            var next = current == null
                ? new Dictionary<string, object?>(StringComparer.Ordinal)
                : new Dictionary<string, object?>(current, StringComparer.Ordinal);
            next[name] = data;
            LogicalData.Value = next;
        }

        public static object? LogicalGetData(string name)
        {
            var current = LogicalData.Value;
            return current != null && current.TryGetValue(name, out var v) ? v : null;
        }

        public static void SetData(string name, object? data) => ThreadData.Value![name] = data;

        public static object? GetData(string name)
            => ThreadData.Value!.TryGetValue(name, out var v) ? v : null;

        public static void FreeNamedDataSlot(string name)
        {
            var current = LogicalData.Value;
            if (current != null && current.ContainsKey(name))
            {
                var next = new Dictionary<string, object?>(current, StringComparer.Ordinal);
                next.Remove(name);
                LogicalData.Value = next;
            }
            ThreadData.Value!.Remove(name);
        }

        /// <summary>Captures the flow-eligible entries into a message's call context.</summary>
        internal static LogicalCallContext Capture()
        {
            var ctx = new LogicalCallContext();
            var current = LogicalData.Value;
            if (current == null) return ctx;
            foreach (var kv in current)
                if (kv.Value is ILogicalThreadAffinative)
                    ctx.SetData(kv.Key, kv.Value);
            return ctx;
        }

        /// <summary>Applies a received call context to the current logical flow (server side).</summary>
        internal static void Restore(LogicalCallContext? ctx)
        {
            if (ctx == null || !ctx.HasInfo) { LogicalData.Value = null; return; }
            var next = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var kv in ctx.Entries) next[kv.Key] = kv.Value;
            LogicalData.Value = next;
        }
    }
}
