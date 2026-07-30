using System;
using Net4x.AppDomains.Internal;
using Xunit;

namespace Net4x.AppDomains.Tests
{
    /// <summary>
    /// Command-line quoting for the arguments a domain is started with.
    /// </summary>
    /// <remarks>
    /// Windows parses a command line in the child, not the parent, so anything mis-quoted here is
    /// re-interpreted as further arguments rather than rejected. A friendly name and an application
    /// base both come from the caller, which is what makes this worth testing directly.
    /// </remarks>
    public class DomainProcessQuotingTests
    {
        [Theory]
        // Ordinary values are simply wrapped.
        [InlineData("plain", "\"plain\"")]
        [InlineData("with space", "\"with space\"")]
        // A trailing backslash would otherwise escape the closing quote and swallow what follows.
        [InlineData(@"C:\dir\", "\"C:\\dir\\\\\"")]
        [InlineData(@"C:\dir\\", "\"C:\\dir\\\\\\\\\"")]
        // An interior backslash is not an escape and must not be doubled.
        [InlineData(@"C:\a\b", "\"C:\\a\\b\"")]
        // An embedded quote ends the argument early unless escaped.
        [InlineData("say \"hi\"", "\"say \\\"hi\\\"\"")]
        // Backslashes in front of a quote are escapes, so they need doubling too.
        [InlineData(@"trail\""x", "\"trail\\\\\\\"x\"")]
        public void Quote_produces_a_single_argument(string value, string expected)
            => Assert.Equal(expected, DomainProcess.Quote(value));

        /// <summary>
        /// The injection the escaping exists to stop: a name that closes its own quote and appends an
        /// option must come back as one argument, not three.
        /// </summary>
        [Fact]
        public void An_injected_option_stays_inside_the_argument()
        {
            var quoted = DomainProcess.Quote("worker\" --config C:\\evil.config");

            // The caller's quote comes back escaped, so it closes nothing: the whole thing is still
            // one argument, and --config is part of the name rather than an option of its own.
            Assert.Equal("\"worker\\\" --config C:\\evil.config\"", quoted);
        }

        /// <summary>End to end: a domain whose name would break the command line still starts.</summary>
        [Fact]
        public void A_domain_named_with_a_quote_still_starts_and_works()
        {
            var setup = new AppDomainSetup2
            {
                ApplicationBase = AppContext.BaseDirectory,
                StartupTimeout = TimeSpan.FromSeconds(60),
            };

            using var domain = AppDomain.CurrentDomain.CreateChildDomain("quoted\" --config nope", setup);

            Assert.Equal(11, domain.CreateInstanceAndUnwrap<Worker>().Add(5, 6));
        }
    }
}
