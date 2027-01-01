using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Web.Script.Serialization;

namespace UsageMonitor
{
    sealed class GeminiTokenStore
    {
        const string FileName = "gemini-token.json";
        const int MaxEncryptedBytes = 1024 * 1024;

        public string RefreshToken;
        public string AccessToken;
        public DateTime? Expiry;
        public string ClientSecret;
        public string Email;
        public string Project;
        public string Plan;

        public bool NeedsRefresh()
        {
            if (string.IsNullOrEmpty(RefreshToken)) return false;
            if (string.IsNullOrEmpty(AccessToken)) return true;
            if (!Expiry.HasValue) return true;
            return Expiry.Value < DateTime.Now.AddMinutes(2);
        }

        public static string PathFor(string folder)
        {
            return AccountPaths.Child(folder, FileName);
        }

        public static GeminiTokenStore Load(string folder)
        {
            string path = PathFor(folder);
            if (!File.Exists(path)) return null;
            byte[] cipher;
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
            {
                if (stream.Length > MaxEncryptedBytes) throw new IOException("gemini token file too large");
                cipher = new byte[(int)stream.Length];
                int read = 0;
                while (read < cipher.Length)
                {
                    int n = stream.Read(cipher, read, cipher.Length - read);
                    if (n <= 0) break;
                    read += n;
                }
                if (read < cipher.Length)
                {
                    var trimmed = new byte[read];
                    Buffer.BlockCopy(cipher, 0, trimmed, 0, read);
                    cipher = trimmed;
                }
            }
            byte[] plain;
            try { plain = ProtectedData.Unprotect(cipher, null, DataProtectionScope.CurrentUser); }
            catch (CryptographicException) { throw new IOException("gemini token file could not be decrypted"); }
            object root = new JavaScriptSerializer { MaxJsonLength = MaxEncryptedBytes }.DeserializeObject(Encoding.UTF8.GetString(plain));
            var store = new GeminiTokenStore();
            store.RefreshToken = Json.Str(root, "refresh_token");
            store.AccessToken = Json.Str(root, "access_token");
            store.Expiry = Fetcher.ParseIso(Json.Str(root, "expiry"));
            store.ClientSecret = Json.Str(root, "client_secret");
            store.Email = Json.Str(root, "email");
            store.Project = Json.Str(root, "project");
            store.Plan = Json.Str(root, "plan");
            return store;
        }

        public void Save(string folder)
        {
            var data = new
            {
                refresh_token = RefreshToken,
                access_token = AccessToken,
                expiry = Expiry.HasValue ? Expiry.Value.ToUniversalTime().ToString("yyyy-MM-ddTHH':'mm':'ssZ") : null,
                client_secret = ClientSecret,
                email = Email,
                project = Project,
                plan = Plan
            };
            string json = new JavaScriptSerializer { MaxJsonLength = MaxEncryptedBytes }.Serialize(data);
            if (json.Length > MaxEncryptedBytes) throw new IOException("gemini token data too large");
            byte[] plain = Encoding.UTF8.GetBytes(json);
            byte[] cipher = ProtectedData.Protect(plain, null, DataProtectionScope.CurrentUser);
            if (cipher.Length > MaxEncryptedBytes) throw new IOException("gemini token data too large");
            string path = PathFor(folder);
            string tmp = AccountPaths.Child(folder, FileName + "." + Guid.NewGuid().ToString("N") + ".tmp");
            bool created = false;
            try
            {
                using (var stream = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    created = true;
                    stream.Write(cipher, 0, cipher.Length);
                    stream.Flush(true);
                }
                if (File.Exists(path)) File.Replace(tmp, path, null);
                else File.Move(tmp, path);
                created = false;
            }
            finally
            {
                if (created)
                {
                    try { File.Delete(tmp); }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
            }
        }
    }
}
