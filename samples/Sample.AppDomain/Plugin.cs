using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace Sample.AppDomains
{
    /// <summary>
    /// A plugin that runs inside a child domain.
    /// </summary>
    /// <remarks>
    /// Every member is <c>virtual</c>. A non-virtual member on a class contract cannot be intercepted,
    /// so it would run on the caller's side instead of in the domain — the proxy factory refuses to
    /// build a proxy rather than let that happen silently.
    /// </remarks>
    public class Plugin : MarshalByRefObject
    {
        /// <summary>Static state. Each domain gets its own copy — the classic reason for domains.</summary>
        private static int _callsInThisDomain;

        private readonly List<string> _log = new();

        public Plugin() { }

        public Plugin(string name) => Name = name;

        public virtual string Name { get; } = "unnamed";

        public virtual int ProcessId => Process.GetCurrentProcess().Id;

        public virtual int Execute(string command)
        {
            _callsInThisDomain++;
            _log.Add(command);
            return _callsInThisDomain;
        }

        public virtual string[] History() => _log.ToArray();

        public virtual Report Summarise() => new()
        {
            PluginName = Name,
            Calls = _callsInThisDomain,
            RanInProcess = ProcessId,
        };

        public virtual void Fail(string why) => throw new InvalidOperationException(why);

        /// <summary>Takes the whole process down. The host application must survive this.</summary>
        public virtual void Crash() => Environment.FailFast("plugin crashed on purpose");

        public virtual string ReadSetting(string key) => Settings.Read(key);
    }

    /// <summary>A plain [Serializable] DTO: travels by value, private fields included.</summary>
    [Serializable]
    public class Report
    {
        private readonly string _stamp = "generated-in-domain";

        public string PluginName;
        public int Calls;
        public int RanInProcess;

        public string Stamp => _stamp;
    }

    /// <summary>Process-wide settings, so a callback and a plugin can share state within a domain.</summary>
    public static class Settings
    {
        private static readonly Dictionary<string, string> Values = new(StringComparer.Ordinal);

        public static void Write(string key, string value)
        {
            lock (Values) Values[key] = value;
        }

        public static string Read(string key)
        {
            lock (Values) return Values.TryGetValue(key, out var v) ? v : "(unset)";
        }

        /// <summary>Target of a DoCallBack. Must be static — a closure cannot cross the boundary.</summary>
        public static void ApplyDefaults()
        {
            Write("mode", "configured-by-callback");
            Write("pid", Process.GetCurrentProcess().Id.ToString());
        }
    }
}
