using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Threading;

namespace Net4x.AppDomains.Tests
{
    /// <summary>A worker that runs inside a child domain. All members virtual — see the proxy rules.</summary>
    public class Worker : MarshalByRefObject
    {
        /// <summary>
        /// Static state. The whole reason application domains existed: this counter must be independent
        /// per domain.
        /// </summary>
        private static int _counter;

        private readonly List<string> _log = new();

        public Worker() { }

        public Worker(string label) => Label = label;

        public virtual string Label { get; } = "default";

        public virtual int ProcessId => Process.GetCurrentProcess().Id;

        public virtual int Increment() => ++_counter;

        public virtual int CounterValue => _counter;

        public virtual int Add(int a, int b) => a + b;

        public virtual Payload RoundTrip(Payload payload) => payload;

        public virtual void Remember(string entry) => _log.Add(entry);

        public virtual string[] Entries() => _log.ToArray();

        public virtual void Boom(string message) => throw new InvalidOperationException(message);

        /// <summary>Kills the process outright. The parent must survive this.</summary>
        public virtual void Suicide() => Environment.FailFast("deliberate domain crash for testing");

        /// <summary>Writes to the child's stdout, which the parent should receive as forwarded output.</summary>
        public virtual void Say(string text) => Console.WriteLine(text);

        /// <summary>Writes to the child's stderr, which must arrive flagged as error output.</summary>
        public virtual void Complain(string text) => Console.Error.WriteLine(text);

        /// <summary>
        /// Throws on a thread nobody is watching, which is what raises
        /// <c>AppDomain.UnhandledException</c> in the child.
        /// </summary>
        /// <remarks>
        /// The throw is delayed so this call can return and its reply reach the parent first. An
        /// unhandled exception terminates the process on .NET Core, and a process that dies mid-reply
        /// would fail the call rather than deliver the event under test.
        /// </remarks>
        public virtual void CrashOnBackgroundThread(string message)
        {
            var thread = new Thread(() =>
            {
                Thread.Sleep(500);
                throw new InvalidOperationException(message);
            })
            {
                IsBackground = false,
                Name = "deliberate-unhandled-exception",
            };
            thread.Start();
        }

        public virtual string ReadDomainData(string key) => AppDomainSlot.Read(key);

        public virtual string WhereAmI() => Assembly.GetExecutingAssembly().Location;
    }

    /// <summary>Set by a DoCallBack, read back through a worker: proves the callback ran in the child.</summary>
    public static class CallbackWitness
    {
        public static void MarkVisited() => AppDomainSlot.Write("callback", "visited-in-" + Process.GetCurrentProcess().Id);

        public static void Throw() => throw new InvalidOperationException("callback failed on purpose");

        /// <summary>Kills the domain from inside a call the parent is waiting on.</summary>
        public static void Suicide() => Environment.FailFast("deliberate domain crash during a domain call");
    }

    /// <summary>Process-wide slot the worker and callbacks share.</summary>
    public static class AppDomainSlot
    {
        private static readonly Dictionary<string, string> Values = new(StringComparer.Ordinal);

        public static void Write(string key, string value)
        {
            lock (Values) Values[key] = value;
        }

        public static string Read(string key)
        {
            lock (Values) return Values.TryGetValue(key, out var v) ? v : null;
        }
    }

    [Serializable]
    public class Payload
    {
        private string _secret = "unset";
        public int Id;
        public string Name;
        public List<int> Numbers = new();

        public string Secret => _secret;
        public void SetSecret(string s) => _secret = s;
    }
}
