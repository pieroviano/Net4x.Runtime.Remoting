using System.Collections;
using System.Reflection;
using System.Runtime.Serialization;

namespace System.Runtime.Remoting.Messaging
{
    /// <summary>A method result travelling from server back to client.</summary>
    [Serializable]
    public class ReturnMessage : IMethodReturnMessage, ISerializable
    {
        private object? _returnValue;
        private object?[] _outArgs;
        private Exception? _exception;
        private LogicalCallContext _callContext;
        private MethodBase? _methodBase;
        private string _uri = string.Empty;
        private string _methodName = string.Empty;
        private string _typeName = string.Empty;
        private Hashtable? _properties;

        public ReturnMessage(object? returnValue, object?[]? outArgs, int outArgsCount,
                             LogicalCallContext? callContext, IMethodCallMessage? request)
        {
            _returnValue = returnValue;
            _outArgs = outArgs ?? Array.Empty<object?>();
            _callContext = callContext ?? new LogicalCallContext();
            CopyRequestInfo(request);
        }

        public ReturnMessage(Exception e, IMethodCallMessage? request)
        {
            _exception = e;
            _outArgs = Array.Empty<object?>();
            _callContext = new LogicalCallContext();
            CopyRequestInfo(request);
        }

        protected ReturnMessage(SerializationInfo info, StreamingContext context)
        {
            _returnValue = info.GetValue("__Return", typeof(object));
            _outArgs = (object?[]?)info.GetValue("__OutArgs", typeof(object[])) ?? Array.Empty<object?>();
            _exception = (Exception?)info.GetValue("__Exception", typeof(Exception));
            _callContext = (LogicalCallContext?)info.GetValue("__CallContext", typeof(LogicalCallContext)) ?? new LogicalCallContext();
            _uri = info.GetString("__Uri") ?? string.Empty;
            _methodName = info.GetString("__MethodName") ?? string.Empty;
            _typeName = info.GetString("__TypeName") ?? string.Empty;
        }

        private void CopyRequestInfo(IMethodCallMessage? request)
        {
            if (request == null) return;
            _uri = request.Uri ?? string.Empty;
            _methodName = request.MethodName;
            _typeName = request.TypeName;
        }

        public string Uri { get => _uri; set => _uri = value; }
        public string MethodName => _methodName;
        public string TypeName => _typeName;
        public object? MethodSignature => null;
        public bool HasVarArgs => false;
        public LogicalCallContext LogicalCallContext => _callContext;
        public IDictionary Properties => _properties ??= new Hashtable();

        public MethodBase MethodBase => _methodBase
            ?? throw new RemotingException("The return message is not bound to a resolved method.");

        internal void BindMethod(MethodBase method) => _methodBase = method;

        public int ArgCount => _outArgs.Length;
        public object?[] Args => _outArgs;
        public string GetArgName(int index) => $"arg{index}";
        public object? GetArg(int argNum) => _outArgs[argNum];

        public int OutArgCount => _outArgs.Length;
        public object?[] OutArgs => _outArgs;
        public string GetOutArgName(int index) => $"arg{index}";
        public object? GetOutArg(int argNum) => _outArgs[argNum];

        public Exception? Exception => _exception;
        public object? ReturnValue => _returnValue;

        public virtual void GetObjectData(SerializationInfo info, StreamingContext context)
        {
            info.AddValue("__Return", _returnValue, typeof(object));
            info.AddValue("__OutArgs", _outArgs, typeof(object[]));
            info.AddValue("__Exception", _exception, typeof(Exception));
            info.AddValue("__CallContext", _callContext, typeof(LogicalCallContext));
            info.AddValue("__Uri", _uri);
            info.AddValue("__MethodName", _methodName);
            info.AddValue("__TypeName", _typeName);
        }
    }
}
