using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;

namespace Net4x.AppDomains.Internal
{
    /// <summary>
    /// Owns the child process: spawns it, completes the startup handshake, pumps its output, and makes
    /// sure it dies.
    /// </summary>
    internal sealed class DomainProcess : IDisposable
    {
        private readonly Process _process;
        private readonly AppDomainSetup2 _setup;
        private readonly StringBuilder _startupDiagnostics = new();
        private readonly ManualResetEventSlim _ready = new(false);
        private volatile string? _readyLine;
        private int _disposed;

        public event Action<string, bool>? OutputReceived;   // (line, isError)
        public event Action? Exited;

        private DomainProcess(Process process, AppDomainSetup2 setup)
        {
            _process = process;
            _setup = setup;
        }

        public int ProcessId { get; private set; }
        public int Port { get; private set; }
        public string ControllerUri { get; private set; } = string.Empty;
        public bool HasExited => _process.HasExited;

        public static DomainProcess Start(string friendlyName, AppDomainSetup2 setup)
        {
            var command = HostLocator.Locate(setup.HostExecutable);
            var applicationBase = setup.ApplicationBase ?? AppContext.BaseDirectory;

            var arguments = new StringBuilder(command.PrefixArguments);
            void Append(string name, string? value)
            {
                if (string.IsNullOrEmpty(value)) return;
                if (arguments.Length > 0) arguments.Append(' ');
                arguments.Append(name).Append(' ').Append(Quote(value!));
            }

            Append("--name", friendlyName);
            Append("--base", applicationBase);
            Append("--parent-pid", CurrentProcessId().ToString(CultureInfo.InvariantCulture));
            Append("--private-bin", setup.PrivateBinPath);
            Append("--config", setup.ConfigurationFile);
            Append("--filter-level", setup.TypeFilterLevel.ToString());

            var startInfo = new ProcessStartInfo
            {
                FileName = command.FileName,
                Arguments = arguments.ToString(),
                WorkingDirectory = Directory.Exists(applicationBase) ? applicationBase : AppContext.BaseDirectory,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };

            foreach (var kv in setup.Environment)
                startInfo.Environment[kv.Key] = kv.Value;

            Process process;
            try
            {
                process = Process.Start(startInfo)
                    ?? throw new InvalidOperationException("Process.Start returned no process.");
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException(
                    $"Could not start the child domain host '{command}'. {ex.Message}", ex);
            }

            var domain = new DomainProcess(process, setup) { ProcessId = process.Id };
            domain.BeginPumping();
            domain.AwaitHandshake(friendlyName, command);
            return domain;
        }

        private void BeginPumping()
        {
            _process.EnableRaisingEvents = true;
            _process.Exited += (_, _) =>
            {
                // Unblock a startup that will now never complete, rather than waiting out the timeout.
                _ready.Set();
                Exited?.Invoke();
            };

            _process.OutputDataReceived += (_, e) =>
            {
                if (e.Data == null) return;

                if (_readyLine == null && e.Data.StartsWith("READY ", StringComparison.Ordinal))
                {
                    _readyLine = e.Data;
                    _ready.Set();
                    return;
                }

                Record(e.Data, isError: false);
            };

            _process.ErrorDataReceived += (_, e) =>
            {
                if (e.Data == null) return;
                Record(e.Data, isError: true);
            };

            _process.BeginOutputReadLine();
            _process.BeginErrorReadLine();
        }

        private void Record(string line, bool isError)
        {
            if (_readyLine == null)
                lock (_startupDiagnostics) _startupDiagnostics.AppendLine((isError ? "err: " : "out: ") + line);

            if (_setup.RedirectChildOutput) OutputReceived?.Invoke(line, isError);
        }

        /// <summary>
        /// Waits for <c>READY &lt;port&gt; &lt;controllerUri&gt;</c>. The child chooses its own port and
        /// reports it, which removes the bind race a parent-chosen port would have.
        /// </summary>
        private void AwaitHandshake(string friendlyName, HostCommand command)
        {
            if (!_ready.Wait(_setup.StartupTimeout))
            {
                var diagnostics = Diagnostics();
                KillNow();
                throw new TimeoutException(
                    $"Child domain '{friendlyName}' did not report readiness within {_setup.StartupTimeout}. " +
                    $"Host: {command}.{diagnostics}");
            }

            if (_readyLine == null)
            {
                var exitCode = _process.HasExited ? _process.ExitCode : -1;
                var diagnostics = Diagnostics();
                KillNow();
                throw new InvalidOperationException(
                    $"Child domain '{friendlyName}' exited during startup with code {exitCode}. " +
                    $"Host: {command}.{diagnostics}");
            }

            var parts = _readyLine.Split(' ');
            if (parts.Length < 3 ||
                !int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var port))
            {
                KillNow();
                throw new InvalidOperationException(
                    $"Child domain '{friendlyName}' sent a malformed handshake: '{_readyLine}'.");
            }

            Port = port;
            ControllerUri = parts[2];
        }

        private string Diagnostics()
        {
            lock (_startupDiagnostics)
            {
                return _startupDiagnostics.Length == 0
                    ? " The child produced no output."
                    : Environment.NewLine + "Child output:" + Environment.NewLine + _startupDiagnostics;
            }
        }

        /// <summary>Waits for a clean exit, then kills. Returns true if the exit was clean.</summary>
        public bool WaitForExitOrKill(TimeSpan timeout)
        {
            try
            {
                if (_process.WaitForExit((int)Math.Max(0, timeout.TotalMilliseconds))) return true;
            }
            catch (InvalidOperationException)
            {
                return true;   // already gone
            }

            KillNow();
            return false;
        }

        /// <summary>
        /// Whether the child is gone, allowing <paramref name="grace"/> for its exit to become
        /// observable.
        /// </summary>
        /// <remarks>
        /// A crashing child breaks the socket before the operating system reports the process as
        /// exited. A bare <see cref="HasExited"/> taken the instant a call fails therefore usually
        /// answers "still running", which is what made the caller's translation of a dead connection
        /// into <see cref="AppDomainUnloadedException"/> a race it normally lost.
        /// </remarks>
        public bool HasExitedWithin(TimeSpan grace)
        {
            try
            {
                return _process.HasExited
                    || _process.WaitForExit((int)Math.Max(0, grace.TotalMilliseconds));
            }
            catch (InvalidOperationException)
            {
                return true;   // no process associated any more, so it is certainly not running
            }
        }

        public void KillNow()
        {
            try
            {
                if (!_process.HasExited) _process.Kill();
            }
            catch (Exception)
            {
                // Racing a natural exit, or no permission; either way there is nothing further to do.
            }
        }

        /// <summary>
        /// Quotes a command-line argument.
        /// </summary>
        /// <remarks>
        /// <para>
        /// A directory path routinely ends with a separator, and on Windows a trailing backslash
        /// escapes the closing quote — so <c>"C:\dir\"</c> arrives as <c>C:\dir" …</c> and swallows
        /// everything after it. The run of trailing backslashes has to be doubled.
        /// </para>
        /// <para>
        /// An embedded quote needs the same treatment for the same reason: unescaped, it ends the
        /// argument early and everything after it is parsed as further arguments. A friendly name comes
        /// from the caller, so <c>CreateChildDomain("x\" --config evil.config")</c> would otherwise
        /// inject a host option.
        /// </para>
        /// </remarks>
        internal static string Quote(string value)
        {
            var quoted = new StringBuilder(value.Length + 2).Append('"');
            var backslashes = 0;

            foreach (var c in value)
            {
                if (c == '\\') { backslashes++; continue; }

                if (c == '"')
                    // A quote is literal only if every backslash ahead of it is escaped as well.
                    quoted.Append('\\', backslashes * 2 + 1).Append('"');
                else
                    quoted.Append('\\', backslashes).Append(c);

                backslashes = 0;
            }

            return quoted.Append('\\', backslashes * 2).Append('"').ToString();
        }

        private static int CurrentProcessId()
        {
#if NET6_0_OR_GREATER
            return Environment.ProcessId;
#else
            using var process = Process.GetCurrentProcess();
            return process.Id;
#endif
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            KillNow();
            _ready.Dispose();
            _process.Dispose();
        }
    }
}
