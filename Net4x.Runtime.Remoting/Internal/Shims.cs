#if !NET8_0_OR_GREATER
namespace System.Runtime.CompilerServices
{
    /// <summary>
    /// Required by the compiler for <c>init</c> accessors and positional records, which netstandard2.0
    /// does not declare. Defining it here is the standard shim; it is never referenced at runtime.
    /// </summary>
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    internal static class IsExternalInit { }
}
#endif
