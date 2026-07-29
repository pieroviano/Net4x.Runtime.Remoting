using System.Collections;
using System.Runtime.Remoting.Messaging;

namespace System.Runtime.Remoting.Channels
{
    /// <summary>A registered transport.</summary>
    public interface IChannel
    {
        string ChannelName { get; }
        int ChannelPriority { get; }

        /// <summary>Splits a url this channel understands into its channel uri and object uri.</summary>
        string? Parse(string url, out string? objectURI);
    }

    /// <summary>A channel that can originate calls.</summary>
    public interface IChannelSender : IChannel
    {
        IMessageSink? CreateMessageSink(string? url, object? remoteChannelData, out string? objectURI);
    }

    /// <summary>A channel that can accept calls.</summary>
    public interface IChannelReceiver : IChannel
    {
        object? ChannelData { get; }
        string[] GetUrlsForUri(string objectURI);
        void StartListening(object? data);
        void StopListening(object? data);
    }

    /// <summary>Out-of-band headers accompanying a message through the sink chain.</summary>
    public interface ITransportHeaders
    {
        object? this[object key] { get; set; }
        IEnumerator GetEnumerator();
    }

    /// <summary>Default <see cref="ITransportHeaders"/>.</summary>
    [Serializable]
    public class TransportHeaders : ITransportHeaders
    {
        private readonly Hashtable _headers = new(StringComparer.OrdinalIgnoreCase);

        public object? this[object key]
        {
            get => _headers[key];
            set => _headers[key] = value;
        }

        public IEnumerator GetEnumerator() => _headers.GetEnumerator();
    }

    /// <summary>Channel data published by a receiver channel, carried inside an <see cref="ObjRef"/>.</summary>
    [Serializable]
    public class ChannelDataStore
    {
        public ChannelDataStore(string[]? channelUris) => ChannelUris = channelUris ?? Array.Empty<string>();

        public string[] ChannelUris { get; set; }

        public object? this[object key]
        {
            get => null;
            set { /* extensible property bag; unused by the built-in channels */ }
        }
    }
}
