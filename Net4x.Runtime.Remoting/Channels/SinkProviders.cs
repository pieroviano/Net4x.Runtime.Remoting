using System.Collections.Generic;
using System.Collections;
using System.Runtime.Remoting.Messaging;

namespace System.Runtime.Remoting.Channels
{
    /// <summary>
    /// Builds a client-side sink that wraps the one below it in the chain.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Deviation.</b> .NET Framework had two chains: <see cref="IMessageSink"/> for messages and
    /// <c>IClientChannelSink</c> for the raw bytes underneath, with a formatter sink joining them. Only
    /// the message chain exists here. A byte-level chain would have to expose the wire format as a
    /// public contract, and this library reserves the right to change it — the format is an
    /// implementation detail shared by two ends that are recompiled together.
    /// </para>
    /// <para>
    /// What that costs: sinks that compress or encrypt the payload have nowhere to live. Encryption is
    /// covered by <c>TcpChannelSecurity</c>. What it keeps: everything sinks are actually used for —
    /// logging, timing, retries, call-context propagation, failure injection — all of which are
    /// message-level concerns. See docs/deviations.md.
    /// </para>
    /// </remarks>
    public interface IClientSinkProvider
    {
        /// <summary>The next provider in the chain, or null at the end.</summary>
        IClientSinkProvider? Next { get; set; }

        /// <summary>
        /// Creates this provider's sink.
        /// </summary>
        /// <param name="channel">The channel building the chain.</param>
        /// <param name="url">The url being connected to.</param>
        /// <param name="nextSink">The sink to delegate to. Never null: the transport is below.</param>
        IMessageSink CreateSink(IChannelSender channel, string url, IMessageSink nextSink);
    }

    /// <summary>Builds a server-side sink that wraps the one below it in the chain.</summary>
    /// <remarks>See <see cref="IClientSinkProvider"/> for why there is no byte-level chain.</remarks>
    public interface IServerSinkProvider
    {
        IServerSinkProvider? Next { get; set; }

        /// <param name="nextSink">The sink to delegate to. Never null: dispatch is below.</param>
        IMessageSink CreateSink(IChannelReceiver? channel, IMessageSink nextSink);
    }

    /// <summary>
    /// Base class for a sink that observes or alters a call and passes it on.
    /// </summary>
    /// <remarks>
    /// Implementing <see cref="IMessageSink"/> directly is fine; this exists because the common case —
    /// do something, delegate, do something — otherwise repeats the same delegation boilerplate in
    /// every sink, and getting the one-way path wrong there is easy and silent.
    /// </remarks>
    public abstract class DelegatingMessageSink : IMessageSink
    {
        protected DelegatingMessageSink(IMessageSink nextSink)
            => NextSink = nextSink ?? throw new ArgumentNullException(nameof(nextSink));

        public IMessageSink? NextSink { get; }

        public virtual IMessage? SyncProcessMessage(IMessage msg) => NextSink!.SyncProcessMessage(msg);

        public virtual IMessageCtrl? AsyncProcessMessage(IMessage msg, IMessageSink? replySink)
            => NextSink!.AsyncProcessMessage(msg, replySink);
    }

    /// <summary>Chain construction shared by the channels.</summary>
    internal static class SinkChain
    {
        /// <summary>
        /// Wraps <paramref name="terminal"/> in each provider, innermost last.
        /// </summary>
        /// <remarks>
        /// Built from the bottom up so the first provider registered is the outermost sink — the order
        /// a reader of the configuration expects, and the order .NET Framework used.
        /// </remarks>
        public static IMessageSink Build(
            IClientSinkProvider? providers, IChannelSender channel, string url, IMessageSink terminal)
        {
            if (providers == null) return terminal;

            var ordered = new List<IClientSinkProvider>();
            for (var p = providers; p != null; p = p.Next) ordered.Add(p);

            var sink = terminal;
            for (var i = ordered.Count - 1; i >= 0; i--)
                sink = ordered[i].CreateSink(channel, url, sink)
                       ?? throw new RemotingException(
                           $"Sink provider '{ordered[i].GetType().FullName}' returned no sink.");

            return sink;
        }

        public static IMessageSink Build(
            IServerSinkProvider? providers, IChannelReceiver? channel, IMessageSink terminal)
        {
            if (providers == null) return terminal;

            var ordered = new List<IServerSinkProvider>();
            for (var p = providers; p != null; p = p.Next) ordered.Add(p);

            var sink = terminal;
            for (var i = ordered.Count - 1; i >= 0; i--)
                sink = ordered[i].CreateSink(channel, sink)
                       ?? throw new RemotingException(
                           $"Sink provider '{ordered[i].GetType().FullName}' returned no sink.");

            return sink;
        }

        /// <summary>Accepts what a channel constructor was handed, which may be a provider or null.</summary>
        public static T? Coerce<T>(object? provider, string parameterName) where T : class
        {
            if (provider == null) return null;
            return provider as T
                ?? throw new ArgumentException(
                    $"'{provider.GetType().FullName}' is not an {typeof(T).Name}. Sink providers must " +
                    $"implement it; .NET Framework's byte-level IClientChannelSinkProvider has no " +
                    "equivalent here — see docs/deviations.md.", parameterName);
        }
    }
}
