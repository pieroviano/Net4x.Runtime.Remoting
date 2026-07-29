using System.Collections.Generic;
using System.Linq;
using System.Runtime.Serialization;
using Net4x.Runtime.Remoting.Internal;

namespace System.Runtime.Remoting
{
    /// <summary>
    /// Default <see cref="IRemotingTypeInfo"/>: records the server type's assembly-qualified name plus
    /// the names of every interface it implements, so the client can decide what a proxy may be cast to
    /// without needing the server type itself to be loadable.
    /// </summary>
    [Serializable]
    public sealed class RemotingTypeInfo : IRemotingTypeInfo, ISerializable
    {
        private string _typeName;
        private readonly string[] _interfaceNames;

        public RemotingTypeInfo(Type type)
        {
            if (type == null) throw new ArgumentNullException(nameof(type));
            _typeName = TypeNameHelper.GetAssemblyQualifiedName(type);
            _interfaceNames = type.GetInterfaces()
                                  .Select(TypeNameHelper.GetAssemblyQualifiedName)
                                  .ToArray();
        }

        public RemotingTypeInfo(string typeName, string[]? interfaceNames)
        {
            _typeName = typeName ?? throw new ArgumentNullException(nameof(typeName));
            _interfaceNames = interfaceNames ?? Array.Empty<string>();
        }

        private RemotingTypeInfo(SerializationInfo info, StreamingContext context)
        {
            _typeName = info.GetString("t") ?? string.Empty;
            _interfaceNames = (string[]?)info.GetValue("i", typeof(string[])) ?? Array.Empty<string>();
        }

        public string TypeName
        {
            get => _typeName;
            set => _typeName = value;
        }

        /// <summary>The assembly-qualified names of the interfaces the server type implements.</summary>
        public IReadOnlyList<string> InterfaceNames => _interfaceNames;

        public bool CanCastTo(Type fromType, object o)
        {
            if (fromType == null) return false;
            if (fromType == typeof(object) || fromType == typeof(MarshalByRefObject)) return true;

            var wanted = TypeNameHelper.GetAssemblyQualifiedName(fromType);
            if (TypeNameHelper.NamesMatch(wanted, _typeName)) return true;
            if (_interfaceNames.Any(n => TypeNameHelper.NamesMatch(wanted, n))) return true;

            // Fall back to a real type check when the server type is loadable on this side too.
            var serverType = TypeNameHelper.ResolveType(_typeName, throwOnError: false);
            return serverType != null && fromType.IsAssignableFrom(serverType);
        }

        public void GetObjectData(SerializationInfo info, StreamingContext context)
        {
            info.AddValue("t", _typeName);
            info.AddValue("i", _interfaceNames, typeof(string[]));
        }
    }

    /// <summary>Default <see cref="IChannelInfo"/>.</summary>
    [Serializable]
    public sealed class ChannelInfo : IChannelInfo, ISerializable
    {
        private object[] _channelData;

        public ChannelInfo(object[]? channelData) => _channelData = channelData ?? Array.Empty<object>();

        private ChannelInfo(SerializationInfo info, StreamingContext context)
            => _channelData = (object[]?)info.GetValue("d", typeof(object[])) ?? Array.Empty<object>();

        public object[] ChannelData
        {
            get => _channelData;
            set => _channelData = value ?? Array.Empty<object>();
        }

        public void GetObjectData(SerializationInfo info, StreamingContext context)
            => info.AddValue("d", _channelData, typeof(object[]));
    }
}
