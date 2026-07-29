namespace System
{
    /// <summary>
    /// A parameterless callback to run inside a child application domain.
    /// </summary>
    /// <remarks>
    /// Declared verbatim: unlike <c>AppDomain</c> and <c>AppDomainSetup</c>, this type is absent from
    /// both netstandard2.0 and net8.0, so the classic name is free.
    /// <para>
    /// The delegate must be a <b>static</b> method, or an instance method on a
    /// <see cref="MarshalByRefObject"/>. A lambda that captures local state compiles to a closure
    /// object, which has no identity the child can reach — such a delegate is rejected with an
    /// explanatory message rather than silently running in the wrong process.
    /// </para>
    /// </remarks>
    public delegate void CrossAppDomainDelegate();

    /// <summary>
    /// A callback invoked in a child domain as it starts, before any other call is dispatched.
    /// </summary>
    /// <remarks>Also absent from both target frameworks, so the classic name is available.</remarks>
    public delegate void AppDomainInitializer(string[] args);
}
