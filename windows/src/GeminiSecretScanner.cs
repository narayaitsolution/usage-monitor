using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading;

namespace UsageMonitor
{
    static class GeminiSecretScanner
    {
        const string ClientId = "1071006060591-tmhssin2h21lcre235vtolojh4g403ep.apps.googleusercontent.com";
        static readonly Regex SecretPattern = new Regex(@"GOCSPX-[A-Za-z0-9_-]{28}", RegexOptions.CultureInvariant);
        const int ChunkSize = 65536;
        const int Overlap = 64;
        const long MaxScanBytes = 512 * 1024 * 1024;
        static readonly TimeSpan ScanTimeout = TimeSpan.FromSeconds(5);

        public static string AgyExePath()
        {
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string path = Path.Combine(local, "agy", "bin", "agy.exe");
            if (File.Exists(path)) return path;
            return FindOnPath("agy.exe") ?? FindOnPath("agy");
        }

        static string FindOnPath(string name)
        {
            string pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
            foreach (string dir in pathEnv.Split(Path.PathSeparator))
            {
                string trimmed = dir.Trim();
                if (trimmed.Length == 0) continue;
                try
                {
                    foreach (string ext in new[] { ".exe", ".cmd", ".bat" })
                    {
                        string candidate = Path.Combine(trimmed, name.EndsWith(ext, StringComparison.OrdinalIgnoreCase) ? name : name + ext);
                        if (File.Exists(candidate)) return candidate;
                    }
                }
                catch { }
            }
            return null;
        }

        public sealed class ScanResult
        {
            public readonly int CandidateCount;
            public readonly long ElapsedMs;
            public readonly List<string> Candidates;
            internal ScanResult(int count, long ms, List<string> candidates)
            {
                CandidateCount = count;
                ElapsedMs = ms;
                Candidates = candidates;
            }
        }

        public static ScanResult Scan(CancellationToken stopping)
        {
            string path = AgyExePath();
            if (path == null || !File.Exists(path))
                throw new FileNotFoundException("agy.exe not found");
            var elapsed = Stopwatch.StartNew();
            var candidates = new List<string>();
            var seen = new HashSet<string>();
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                long fileLen = stream.Length;
                long cap = Math.Min(fileLen, MaxScanBytes);
                byte[] buffer = new byte[ChunkSize];
                string carry = "";
                long position = 0;
                while (position < cap)
                {
                    if (stopping.IsCancellationRequested) throw new OperationCanceledException(stopping);
                    if (elapsed.Elapsed > ScanTimeout) throw new TimeoutException("agy.exe scan timed out");
                    int toRead = (int)Math.Min(ChunkSize, cap - position);
                    int read = stream.Read(buffer, 0, toRead);
                    if (read <= 0) break;
                    position += read;
                    string text = carry + System.Text.Encoding.ASCII.GetString(buffer, 0, read);
                    foreach (Match m in SecretPattern.Matches(text))
                    {
                        if (seen.Add(m.Value))
                            candidates.Add(m.Value);
                    }
                    carry = text.Length > Overlap ? text.Substring(text.Length - Overlap) : text;
                }
            }
            elapsed.Stop();
            return new ScanResult(candidates.Count, elapsed.ElapsedMilliseconds, candidates);
        }
    }
}
