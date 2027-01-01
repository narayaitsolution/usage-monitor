using System;
using System.IO;
using System.Threading.Tasks;

namespace UsageMonitor
{
    static class AccountPaths
    {
        public static string AppFolder(params string[] parts)
        {
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            RejectReparsePoint(local);
            string path = Child(local, "UsageMonitor");
            foreach (string part in parts) path = Child(path, part);
            return path;
        }

        public static string Child(string directory, string name)
        {
            string parent = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar);
            string path = Path.GetFullPath(Path.Combine(directory, name));
            string actualParent = Path.GetDirectoryName(path);
            if (actualParent == null || !string.Equals(actualParent.TrimEnd(Path.DirectorySeparatorChar), parent, StringComparison.OrdinalIgnoreCase))
                throw new IOException("invalid web storage path");
            RejectReparsePoint(path);
            return path;
        }

        static void RejectReparsePoint(string path)
        {
            FileAttributes attributes;
            try { attributes = File.GetAttributes(path); }
            catch (FileNotFoundException) { return; }
            catch (DirectoryNotFoundException) { return; }
            if ((attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("web storage path is a reparse point");
        }

        public static async Task<bool> DeleteProfile(Func<string> getPath)
        {
            for (int attempt = 0; attempt < 12; attempt++)
            {
                try
                {
                    Directory.Delete(getPath(), true);
                    return true;
                }
                catch (DirectoryNotFoundException) { return true; }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                if (attempt < 11) await Task.Delay(250);
            }
            return false;
        }
    }
}
