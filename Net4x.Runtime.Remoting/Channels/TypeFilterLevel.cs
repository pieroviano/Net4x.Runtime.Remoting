namespace System.Runtime.Remoting.Channels
{
    /// <summary>
    /// How permissive the deserializer is about the types it will reconstruct.
    /// </summary>
    /// <remarks>
    /// Same concept and same values as .NET Framework. <see cref="Low"/> is the default, as it was
    /// there. Deserialization of arbitrary types is the classic remoting attack surface, and this
    /// library owns its own formatter, so it owns the mitigation too.
    /// </remarks>
    public enum TypeFilterLevel
    {
        /// <summary>
        /// Only types on the safe list are reconstructed: BCL primitives and value types, strings,
        /// arrays and collections of permitted types, remoting's own message types, and application
        /// types from assemblies explicitly allowed via
        /// <see cref="RemotingConfiguration.AllowAssembly(System.Reflection.Assembly)"/>.
        /// </summary>
        Low = 2,

        /// <summary>
        /// Any resolvable <c>[Serializable]</c> type is reconstructed. The hard deny list still applies.
        /// Use only when both ends of the channel are trusted.
        /// </summary>
        Full = 3,
    }
}
