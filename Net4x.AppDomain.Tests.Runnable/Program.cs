using System;

namespace Net4x.AppDomains.Tests.Runnable
{
    /// <summary>
    /// The assembly <c>ChildAppDomain.ExecuteAssembly</c> tests run.
    /// </summary>
    /// <remarks>
    /// Prints its own process id so the test can prove the entry point ran in the child rather than in
    /// the test process, and returns the exit code named by its first argument so the return value and
    /// the argument array are both observable from the parent.
    /// </remarks>
    public static class Program
    {
        /// <summary>Prefix the test greps for in the forwarded output.</summary>
        public const string Marker = "runnable-fixture:";

        public static int Main(string[] args)
        {
            Console.WriteLine($"{Marker} pid={Environment.ProcessId} args=[{string.Join(",", args)}]");
            return args.Length > 0 && int.TryParse(args[0], out var exitCode) ? exitCode : 0;
        }
    }
}
