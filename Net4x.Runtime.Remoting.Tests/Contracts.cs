using System;
using System.Collections.Generic;
using System.Runtime.Remoting.Messaging;
using System.Runtime.Serialization;

namespace Net4x.Runtime.Remoting.Tests
{
    // ---------------------------------------------------------------- DTOs

    [Serializable]
    public class Order
    {
        private string _secret = "hidden";     // private field must round-trip
        public int Id;
        public string Customer;
        public decimal Total;
        public DateTime Placed;
        public List<string> Lines = new();

        [NonSerialized]
        public string NotSent = "should-not-travel";

        public string RevealSecret() => _secret;
        public void SetSecret(string s) => _secret = s;
    }

    [Serializable]
    public class Node
    {
        public string Name;
        public Node Next;      // cycles
        public Node Self;
    }

    [Serializable]
    public class CustomSerializable : ISerializable
    {
        public int A;
        public string B;

        public CustomSerializable() { }

        protected CustomSerializable(SerializationInfo info, StreamingContext context)
        {
            A = info.GetInt32("a");
            B = info.GetString("b");
        }

        public void GetObjectData(SerializationInfo info, StreamingContext context)
        {
            info.AddValue("a", A);
            info.AddValue("b", B);
        }
    }

    [Serializable]
    public class WithCallbacks : IDeserializationCallback
    {
        public int Value;
        [NonSerialized] public bool OnDeserializedRan;
        [NonSerialized] public bool OnDeserializationRan;

        [OnDeserialized]
        private void AfterDeserialized(StreamingContext ctx) => OnDeserializedRan = true;

        public void OnDeserialization(object sender) => OnDeserializationRan = true;
    }

    public enum Priority { Low = 1, High = 9 }

    [Serializable]
    public class BaseDto { protected int shadowed = 1; public int GetBase() => shadowed; }

    [Serializable]
    public class DerivedDto : BaseDto
    {
        private new int shadowed = 2;   // same field name in the hierarchy
        public int GetDerived() => shadowed;
        public void Set(int b, int d) { typeof(BaseDto).GetField("shadowed", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic).SetValue(this, b); shadowed = d; }
    }

    [Serializable]
    public class CustomFailure : Exception
    {
        public int Code { get; set; }
        public CustomFailure() { }
        public CustomFailure(string message, int code) : base(message) => Code = code;
        protected CustomFailure(SerializationInfo info, StreamingContext context) : base(info, context)
            => Code = info.GetInt32("code");

        // CS0672: the base member is obsolete (SYSLIB0051), so an override has to say so as well.
        [Obsolete(DiagnosticId = "SYSLIB0051")]
        public override void GetObjectData(SerializationInfo info, StreamingContext context)
        {
            base.GetObjectData(info, context);
            info.AddValue("code", Code);
        }
    }

    // ---------------------------------------------------------------- contracts

    public interface IOrderService
    {
        Order Get(int id);
        int Add(int a, int b);
        string Concat(string a, string b);
        void Ping();
        int Sum(int[] values);
        Priority Escalate(Priority p);
        bool TryLookup(int id, out Order order);
        void Accumulate(ref int total, int add);
        T Echo<T>(T value);
        Order RoundTrip(Order order);
        void Fail(string message);
        void FailCustom(string message, int code);
        int Overloaded(int x);
        string Overloaded(string x);
        void Subscribe(ICallback callback);
        int CallbackCount { get; }
        string Name { get; set; }

        /// <summary>Returns without waiting for the server, so nothing it does comes back.</summary>
        [OneWay]
        void FireAndForget(string message);

        /// <summary>Throws on the server. A one-way caller must never see it.</summary>
        [OneWay]
        void FireAndFail();

        int FireAndForgetCount { get; }
        string LastFireAndForget { get; }

        /// <summary>Reads a logical call-context slot on the server side.</summary>
        string ReadFlowedContext(string key);
    }

    /// <summary>
    /// A call-context value that travels. Only entries implementing
    /// <see cref="ILogicalThreadAffinative"/> cross the wire, matching .NET Framework.
    /// </summary>
    [Serializable]
    public class FlowedValue : ILogicalThreadAffinative
    {
        public string Value;
    }

    public interface ICallback
    {
        void Notify(string message);
    }

    // ---------------------------------------------------------------- server impl

    public class OrderService : MarshalByRefObject, IOrderService
    {
        public static int InstanceCount;
        private readonly List<ICallback> _callbacks = new();
        private string _name = "orders";

        public OrderService() => System.Threading.Interlocked.Increment(ref InstanceCount);

        public Order Get(int id) => new()
        {
            Id = id,
            Customer = "ACME",
            Total = 42.50m,
            Placed = new DateTime(2026, 7, 29, 12, 0, 0, DateTimeKind.Utc),
            Lines = { "widget", "gadget" },
            NotSent = "server-only",
        };

        public int Add(int a, int b) => a + b;
        public string Concat(string a, string b) => a + b;
        public void Ping() { }
        public int Sum(int[] values) { var t = 0; foreach (var v in values) t += v; return t; }
        public Priority Escalate(Priority p) => p == Priority.Low ? Priority.High : Priority.Low;

        public bool TryLookup(int id, out Order order)
        {
            if (id <= 0) { order = null; return false; }
            order = Get(id);
            return true;
        }

        public void Accumulate(ref int total, int add) => total += add;

        public T Echo<T>(T value) => value;

        public Order RoundTrip(Order order) => order;

        public void Fail(string message) => throw new InvalidOperationException(message);

        public void FailCustom(string message, int code) => throw new CustomFailure(message, code);

        public int Overloaded(int x) => x * 2;
        public string Overloaded(string x) => x + x;

        public void Subscribe(ICallback callback)
        {
            _callbacks.Add(callback);
            callback.Notify("subscribed");
        }

        public int CallbackCount => _callbacks.Count;

        public string Name { get => _name; set => _name = value; }

        private int _fireAndForgetCount;
        private string _lastFireAndForget;

        public void FireAndForget(string message)
        {
            _lastFireAndForget = message;
            System.Threading.Interlocked.Increment(ref _fireAndForgetCount);
        }

        public void FireAndFail() => throw new InvalidOperationException("one-way failure on the server");

        public int FireAndForgetCount => System.Threading.Volatile.Read(ref _fireAndForgetCount);
        public string LastFireAndForget => _lastFireAndForget;

        public string ReadFlowedContext(string key)
            => (CallContext.LogicalGetData(key) as FlowedValue)?.Value;
    }

    /// <summary>A class contract whose members are all virtual — proxyable.</summary>
    public class VirtualService : MarshalByRefObject
    {
        public virtual int Double(int x) => x * 2;
        public virtual string Label { get; set; } = "local";
    }

    /// <summary>A class contract with a non-virtual member — must be rejected by the proxy factory.</summary>
    public class NonVirtualService : MarshalByRefObject
    {
        public int Double(int x) => x * 2;              // NOT virtual
        public virtual int Triple(int x) => x * 3;
    }

    /// <summary>Same shape, but explicitly opted out.</summary>
    [System.Runtime.Remoting.Proxies.RemotingProxyOptions(
        NonVirtualMembers = System.Runtime.Remoting.Proxies.NonVirtualMemberHandling.RunLocally)]
    public class OptedOutService : MarshalByRefObject
    {
        public int LocalOnly(int x) => x * 2;
        public virtual int Remoted(int x) => x * 3;
    }

    public class CallbackSink : MarshalByRefObject, ICallback
    {
        public readonly List<string> Received = new();
        public void Notify(string message) { lock (Received) Received.Add(message); }
    }

    // ---------------------------------------------------------------- guard scenarios

    public interface IThing
    {
        int Compute(int x);
    }

    /// <summary>
    /// Implements <see cref="IThing"/> with a non-virtual method. C# compiles an implicit interface
    /// implementation as virtual-final, which is just as un-overridable as non-virtual — but the
    /// interface slot itself can still be re-implemented by a proxy.
    /// </summary>
    [System.Runtime.Remoting.Proxies.RemotingProxyOptions(
        NonVirtualMembers = System.Runtime.Remoting.Proxies.NonVirtualMemberHandling.RunLocally)]
    public class SealedImplService : MarshalByRefObject, IThing
    {
        public int Compute(int x) => x * 2;      // runs locally through a class-typed reference
    }

    /// <summary>Not serializable by any route, so it cannot cross a remoting boundary.</summary>
    public class Unmarshalable
    {
        public int X;
    }

    public interface IUnremotable
    {
        Unmarshalable GetBad();
        void TakeBad(Unmarshalable value);
        int Fine(int x);
    }
}
