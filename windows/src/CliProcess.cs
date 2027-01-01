using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace UsageMonitor
{
    static class CliProcess
    {
        static readonly SemaphoreSlim slots = new SemaphoreSlim(2, 2);
        static readonly string[] excluded = { "CLAUDE", "ANTHROPIC_", "CODEX_", "OPENAI_" };

        static IEnumerable<string> PathDirectories()
        {
            string current = Path.GetFullPath(Environment.CurrentDirectory).TrimEnd('\\');
            foreach (string entry in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';'))
            {
                string path = entry.Trim().Trim('"');
                if (path.Length < 3 || !char.IsLetter(path[0]) || path[1] != ':' || path[2] != '\\') continue;
                string absolute;
                try { absolute = Path.GetFullPath(path); }
                catch (Exception error)
                {
                    if (error is ArgumentException || error is NotSupportedException || error is PathTooLongException) continue;
                    throw;
                }
                if (!string.Equals(absolute.TrimEnd('\\'), current, StringComparison.OrdinalIgnoreCase)) yield return absolute;
            }
        }

        public static string Find(string service)
        {
            string name = service == "chatgpt" ? "codex" : service == "claude" ? "claude" : null;
            if (name == null) return null;
            string[] directories = PathDirectories().ToArray();
            foreach (string extension in new[] { ".exe", ".cmd" })
                foreach (string directory in directories)
                {
                    string path = Path.Combine(directory, name + extension);
                    if (extension == ".cmd" && path.Any(character => character == '%' || char.IsControl(character))) continue;
                    if (File.Exists(path)) return path;
                }
            return null;
        }

        static string Variables(string service, string directory)
        {
            IDictionary inherited = Environment.GetEnvironmentVariables();
            var variables = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (string name in inherited.Keys)
            {
                if (excluded.Any(prefix => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))) continue;
                variables[name] = (string)inherited[name];
            }
            variables["PATH"] = string.Join(";", PathDirectories());
            variables["NoDefaultCurrentDirectoryInExePath"] = "1";
            variables["HOME"] = directory;
            variables["USERPROFILE"] = directory;
            string drive = Path.GetPathRoot(directory);
            variables["HOMEDRIVE"] = drive.TrimEnd('\\');
            variables["HOMEPATH"] = directory.Substring(drive.Length - 1);
            variables[service == "chatgpt" ? "CODEX_HOME" : "CLAUDE_CONFIG_DIR"] = directory;
            variables["BROWSER"] = "true";
            variables["NO_COLOR"] = "1";
            return string.Join("\0", variables.Select(entry => entry.Key + "=" + entry.Value)) + "\0\0";
        }

        public static T Run<T>(string service, string directory, string arguments,
            CancellationToken stopping, Func<CliJob, T> use)
        {
            slots.Wait(stopping);
            try
            {
                stopping.ThrowIfCancellationRequested();
                string path = Find(service);
                if (path == null) throw new FileNotFoundException("official cli missing");
                return RunResolved(service, directory, arguments, path, stopping, use);
            }
            finally { slots.Release(); }
        }

        static T RunResolved<T>(string service, string directory, string arguments,
            string path, CancellationToken stopping, Func<CliJob, T> use)
        {
            bool shim = path.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase);
            string application = shim ? Path.Combine(Environment.SystemDirectory, "cmd.exe") : path;
            string command = "\"" + path + "\" " + arguments;
            if (shim) command = "\"" + application + "\" /d /v:off /s /c \"" + command + "\"";
            using (var job = new CliJob(application, command, directory, Variables(service, directory), service == "claude"))
            {
                Task drain = job.Error == null ? null : Task.Run(() => Drain(job.Error));
                try
                {
                    // Cancellation can come from the UI thread, which must not wait for the CLI
                    using (stopping.Register(() => Task.Run(() => Stop(job))))
                    {
                        T result = use(job);
                        stopping.ThrowIfCancellationRequested();
                        return result;
                    }
                }
                finally
                {
                    job.StopGracefully();
                    job.Wait();
                    if (drain != null) drain.GetAwaiter().GetResult();
                }
            }
        }

        static void Stop(CliJob job)
        {
            try { job.StopGracefully(); }
            catch (Exception) { }
        }

        public static void Drain(StreamReader output)
        {
            var buffer = new char[4096];
            while (output.Read(buffer, 0, buffer.Length) != 0) { }
        }
    }
}
