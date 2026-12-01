#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Process = System.Diagnostics.Process;
using ProcessStartInfo = System.Diagnostics.ProcessStartInfo;

namespace Paradise.Assets.Pipeline
{
    /// <summary>Subprocess and executable-resolution helpers.</summary>
    public static class ProcessTools
    {
        public readonly record struct ProcessResult(bool Started, bool TimedOut, int ExitCode, string Stdout, string Stderr)
        {
            public bool Succeeded => Started && !TimedOut && ExitCode == 0;

            /// <summary>One line naming which of the three ways a run can fail, with the tool's own output after it.</summary>
            public string Describe(string what, int timeoutMilliseconds) =>
                !Started ? $"{what} could not be started: {Stderr.Trim()}"
                : TimedOut ? $"{what} timed out after {(timeoutMilliseconds >= 60_000 ? $"{timeoutMilliseconds / 60_000} minute(s)" : $"{timeoutMilliseconds / 1_000} second(s)")}.\n{Stdout}{Stderr}"
                : $"{what} failed (code {ExitCode}).\n{Stdout}{Stderr}";
        }

        private const int TextFileBusyAttempts = 8;
        private const int TextFileBusy = 26; // ETXTBSY, the same number on Linux and macOS

        private static bool IsTextFileBusy(System.ComponentModel.Win32Exception exception)
            => !OperatingSystem.IsWindows() && exception.NativeErrorCode == TextFileBusy;

        public static ProcessResult Run(
            string fileName,
            string arguments,
            int timeoutMilliseconds,
            IReadOnlyDictionary<string, string>? environment = null)
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };

            // A tool must not outlive the build that started it: if this process dies without
            // reaching Kill below (a crash, SIGKILL, a closed terminal), the OS ends the tool too.
            // .NET 11 implements it on Linux (parent-death signal) and Windows (job object).
#if NET11_0_OR_GREATER
            // KillOnParentExit is new in .NET 11; under net10.0 an abruptly ended parent leaves the tool running.
            if (OperatingSystem.IsLinux() || OperatingSystem.IsWindows())
            {
                startInfo.KillOnParentExit = true;
            }
#endif

            if (environment != null)
            {
                foreach (KeyValuePair<string, string> entry in environment)
                {
                    startInfo.EnvironmentVariables[entry.Key] = entry.Value;
                }
            }

            // A file that exists but is not executable, or is the wrong architecture, throws
            // here rather than failing the child; that is a tool problem to report, not a crash.
            Process? process;
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    process = Process.Start(startInfo);
                    break;
                }
                catch (System.ComponentModel.Win32Exception exception) when (IsTextFileBusy(exception) && attempt < TextFileBusyAttempts)
                {
                    // Linux refuses to exec a file some process holds open for writing. A tool
                    // written just now (a bootstrap, a test's fake) is held by any child another
                    // thread forked while the write was open, until that child execs; wait it out.
                    Thread.Sleep(10 * attempt);
                }
                catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
                {
                    return new ProcessResult(false, false, -1, string.Empty, $"{fileName}: {exception.Message}");
                }
            }

            if (process == null)
            {
                return new ProcessResult(false, false, -1, string.Empty, $"{fileName}: the process did not start");
            }

            using Process owned = process;

            Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync();
            Task<string> stderrTask = process.StandardError.ReadToEndAsync();

            if (!process.WaitForExit(timeoutMilliseconds))
            {
                Kill(process);
                process.WaitForExit(5_000);
                try
                {
                    Task.WhenAll(stdoutTask, stderrTask).Wait(1_000);
                }
                catch
                {
                }

                return new ProcessResult(true, true, -1, CompletedOutput(stdoutTask), CompletedOutput(stderrTask));
            }

            // WaitForExit(timeout) does not guarantee the async streams are drained.
            process.WaitForExit();
            return new ProcessResult(true, false, process.ExitCode, stdoutTask.GetAwaiter().GetResult(), stderrTask.GetAwaiter().GetResult());
        }

        /// <summary>Env var, then candidate paths, then PATH; the first file that is runnable, not merely present.</summary>
        public static string? FindExecutable(string? environmentVariableValue, IEnumerable<string> candidatePaths, string executableName)
        {
            if (!string.IsNullOrWhiteSpace(environmentVariableValue) && IsRunnable(environmentVariableValue))
            {
                return environmentVariableValue;
            }

            foreach (string candidate in candidatePaths)
            {
                if (IsRunnable(candidate))
                {
                    return candidate;
                }
            }

            foreach (string candidate in ExecutableSearchPaths(executableName))
            {
                if (IsRunnable(candidate))
                {
                    return candidate;
                }
            }

            return null;
        }

        /// <summary>Exists and, off Windows, carries an execute bit. An unpacked archive without one would otherwise be found and then fail to start.</summary>
        public static bool IsRunnable(string path)
        {
            if (!File.Exists(path))
            {
                return false;
            }

            if (OperatingSystem.IsWindows())
            {
                return true;
            }

            const UnixFileMode anyExecute = UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;
            try
            {
                return (File.GetUnixFileMode(path) & anyExecute) != 0;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }

        public static IEnumerable<string> ExecutableSearchPaths(string executableName)
        {
            string path = Environment.GetEnvironmentVariable("PATH") ?? "";
            string[] extensions = OperatingSystem.IsWindows()
                ? (Environment.GetEnvironmentVariable("PATHEXT") ?? ".EXE").Split(';')
                : new[] { "" };

            foreach (string directory in path.Split(Path.PathSeparator))
            {
                if (string.IsNullOrWhiteSpace(directory))
                {
                    continue;
                }

                foreach (string extension in extensions)
                {
                    yield return Path.Combine(directory, executableName + extension);
                }
            }
        }

        // CommandLineToArgvW rules: a run of backslashes before a quote must be doubled, or a
        // trailing backslash ("C:\dir\") escapes the closing quote.
        public static string QuoteArgument(string argument)
        {
            var builder = new StringBuilder();
            builder.Append('"');
            int backslashes = 0;
            foreach (char c in argument)
            {
                if (c == '\\')
                {
                    backslashes++;
                    continue;
                }

                if (c == '"')
                {
                    builder.Append('\\', backslashes * 2 + 1);
                    builder.Append('"');
                    backslashes = 0;
                    continue;
                }

                if (backslashes > 0)
                {
                    builder.Append('\\', backslashes);
                    backslashes = 0;
                }

                builder.Append(c);
            }

            builder.Append('\\', backslashes * 2);
            builder.Append('"');
            return builder.ToString();
        }

        private static void Kill(Process process)
        {
            try
            {
                if (!process.HasExited)
                {
                    // The whole tree: `dotnet run` wrappers would otherwise leave the real tool running.
                    process.Kill(entireProcessTree: true);
                }
            }
            catch (InvalidOperationException)
            {
            }
            catch (System.ComponentModel.Win32Exception)
            {
            }
        }

        private static string CompletedOutput(Task<string> outputTask)
        {
            if (!outputTask.IsCompleted)
            {
                return string.Empty;
            }

            try
            {
                return outputTask.GetAwaiter().GetResult();
            }
            catch (Exception exception)
            {
                return $"[Failed to read process output: {exception.Message}]\n";
            }
        }
    }
}
