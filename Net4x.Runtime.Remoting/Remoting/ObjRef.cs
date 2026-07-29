using System.Runtime.Serialization;
using Net4x.Runtime.Remoting.Internal;

namespace System.Runtime.Remoting
{
    /// <summary>
    /// The serializable stand-in for a <see cref="MarshalByRefObject"/> that has crossed a process
    /// boundary. This is the hinge of the whole library: whenever the serializer meets an MBR-derived
    /// instance it writes an <see cref="ObjRef"/> instead of the object's state, and on the far side
    /// <see cref="GetRealObject"/> turns it back into either the real instance (if it came home) or a
    /// generated proxy.
    /// </summary>
    /// <remarks>
    /// Deviation from .NET Framework: <see cref="URI"/> holds the FULL url (<c>tcp://host:port/obj.rem</c>)
    /// rather than the path-only object uri, because we control both ends and a self-contained reference
    /// removes an entire class of channel-resolution ambiguity. <see cref="ChannelInfo"/> still carries
    /// the channel urls for API compatibility.
    /// </remarks>
    [Serializable]
    public class ObjRef : IObjectReference, ISerializable
    {
        private string? _uri;
        private IRemotingTypeInfo? _typeInfo;
        private IChannelInfo? _channelInfo;
        private IEnvoyInfo? _envoyInfo;
        private string _processId = RemotingIdentity.ProcessId;

        public ObjRef() { }

        public ObjRef(MarshalByRefObject o, Type requestedType)
        {
            if (o == null) throw new ArgumentNullException(nameof(o));
            if (requestedType == null) throw new ArgumentNullException(nameof(requestedType));

            var objRef = RemotingServices.Marshal(o, null, requestedType);
            _uri = objRef._uri;
            _typeInfo = objRef._typeInfo;
            _channelInfo = objRef._channelInfo;
            _envoyInfo = objRef._envoyInfo;
            _processId = objRef._processId;
        }

        protected ObjRef(SerializationInfo info, StreamingContext context)
        {
            _uri = info.GetString("uri");
            _processId = info.GetString("pid") ?? string.Empty;
            _typeInfo = (IRemotingTypeInfo?)info.GetValue("ti", typeof(IRemotingTypeInfo));
            _channelInfo = (IChannelInfo?)info.GetValue("ci", typeof(IChannelInfo));
        }

        /// <summary>Internal construction used by <see cref="RemotingServices.Marshal(MarshalByRefObject)"/>.</summary>
        internal ObjRef(string uri, IRemotingTypeInfo typeInfo, IChannelInfo channelInfo)
        {
            _uri = uri;
            _typeInfo = typeInfo;
            _channelInfo = channelInfo;
        }

        public virtual string? URI
        {
            get => _uri;
            set => _uri = value;
        }

        public virtual IRemotingTypeInfo? TypeInfo
        {
            get => _typeInfo;
            set => _typeInfo = value;
        }

        public virtual IChannelInfo? ChannelInfo
        {
            get => _channelInfo;
            set => _channelInfo = value;
        }

        public virtual IEnvoyInfo? EnvoyInfo
        {
            get => _envoyInfo;
            set => _envoyInfo = value;
        }

        /// <summary>Identifies the process that owns the real object.</summary>
        internal string ProcessId
        {
            get => _processId;
            set => _processId = value;
        }

        /// <summary>
        /// True when the real object lives in this process. There are no AppDomains off .NET Framework,
        /// so this is equivalent to <see cref="IsFromThisProcess"/>.
        /// </summary>
        public bool IsFromThisAppDomain() => IsFromThisProcess();

        public bool IsFromThisProcess()
            => string.Equals(_processId, RemotingIdentity.ProcessId, StringComparison.Ordinal);

        /// <summary>
        /// Called by the deserializer. Returns the real object when the reference has come back to its
        /// owning process, otherwise a proxy.
        /// </summary>
        public virtual object GetRealObject(StreamingContext context)
        {
            if (IsFromThisProcess())
            {
                var objectUri = RemotingUrl.GetObjectUri(_uri);
                if (objectUri != null && IdentityTable.TryGetServerObject(objectUri, out var real) && real != null)
                    return real;
            }

            return RemotingServices.Unmarshal(this);
        }

        public virtual void GetObjectData(SerializationInfo info, StreamingContext context)
        {
            info.AddValue("uri", _uri);
            info.AddValue("pid", _processId);
            info.AddValue("ti", _typeInfo, typeof(IRemotingTypeInfo));
            info.AddValue("ci", _channelInfo, typeof(IChannelInfo));
        }

        public override string ToString() => $"ObjRef({_uri})";
    }
}
