using System.Collections;
using System.Reflection;

namespace System.Runtime.Remoting.Messaging
{
    /// <summary>A remoting message. The dictionary carries the message's named properties.</summary>
    public interface IMessage
    {
        IDictionary Properties { get; }
    }

    /// <summary>Common surface of call and return messages.</summary>
    public interface IMethodMessage : IMessage
    {
        string Uri { get; }
        string MethodName { get; }
        string TypeName { get; }
        object? MethodSignature { get; }
        int ArgCount { get; }
        object?[] Args { get; }
        bool HasVarArgs { get; }
        LogicalCallContext LogicalCallContext { get; }
        MethodBase MethodBase { get; }

        string GetArgName(int index);
        object? GetArg(int argNum);
    }

    /// <summary>A call travelling from client to server.</summary>
    public interface IMethodCallMessage : IMethodMessage
    {
        int InArgCount { get; }
        object?[] InArgs { get; }
        string GetInArgName(int index);
        object? GetInArg(int argNum);
    }

    /// <summary>A result travelling from server back to client.</summary>
    public interface IMethodReturnMessage : IMethodMessage
    {
        int OutArgCount { get; }
        object?[] OutArgs { get; }
        Exception? Exception { get; }
        object? ReturnValue { get; }
        string GetOutArgName(int index);
        object? GetOutArg(int argNum);
    }

    /// <summary>A stage in the client- or server-side message pipeline.</summary>
    public interface IMessageSink
    {
        IMessageSink? NextSink { get; }
        IMessage? SyncProcessMessage(IMessage msg);
        IMessageCtrl? AsyncProcessMessage(IMessage msg, IMessageSink? replySink);
    }

    /// <summary>Handle on an in-flight asynchronous message.</summary>
    public interface IMessageCtrl
    {
        void Cancel(int msToCancel);
    }

    /// <summary>Marks call context data that flows across a remoting boundary.</summary>
    public interface ILogicalThreadAffinative { }

    /// <summary>
    /// Marks a method whose result the caller does not wait for. Applied by the proxy emitter: a
    /// one-way method sends its frame and returns immediately.
    /// </summary>
    [AttributeUsage(AttributeTargets.Method, AllowMultiple = false, Inherited = true)]
    public class OneWayAttribute : Attribute { }
}
