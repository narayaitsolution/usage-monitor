using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Mail;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace UsageMonitor
{
    sealed class WebAccount
    {
        public readonly string Id;
        public readonly string Service;
        public readonly ProviderDef Provider;
        public readonly CancellationTokenSource Removed = new CancellationTokenSource();
        public string Email { get; private set; }
        public string Label { get { return Email ?? Provider.Title; } }
        public string Kind { get { return Service == "gemini" ? "gemini" : "cli"; } }
        public string PendingKey { get { return Kind + ":" + Id; } }
        public bool SigningIn { get; set; }

        public WebAccount(string id, string service, string email, UsageDispatch usage)
        {
            Id = id;
            Service = service;
            Provider = new ProviderDef
            {
                Id = "web-" + id, Title = "ChatGPT", Short = "GPT", Accent = Fetcher.GptColor,
                Fetch = () => usage.Fetch(this), Installed = () => !Removed.IsCancellationRequested
            };
            if (service == "claude")
            {
                Provider.Title = "Claude";
                Provider.Short = "Claude";
                Provider.Accent = Fetcher.ClaudeColor;
            }
            if (service == "gemini")
            {
                Provider.Title = "Gemini";
                Provider.Short = "Gem";
                Provider.Accent = Fetcher.GeminiColor;
            }
            SetEmail(email);
        }

        public void SetEmail(string email)
        {
            Email = ValidEmail(email);
            Provider.MenuTitle = Provider.Title
                + (Email == null ? "" : " (" + Email.Replace("&", "&&") + ")");
        }

        public static string ValidEmail(string value)
        {
            if (string.IsNullOrEmpty(value) || value.Length > 254 || value.Any(char.IsControl)) return null;
            try { return new MailAddress(value).Address == value ? value : null; }
            catch (FormatException) { return null; }
        }
    }

    sealed class AccountStore
    {
        const string Setting = "WebAccounts";
        const int MaxAccounts = 10, MaxPending = 256, MaxSettingsLength = 65536;
        readonly JavaScriptSerializer serializer = new JavaScriptSerializer { MaxJsonLength = MaxSettingsLength };
        readonly List<WebAccount> accounts = new List<WebAccount>();
        readonly HashSet<string> pending = new HashSet<string>(StringComparer.Ordinal);
        readonly UsageDispatch usage;

        public static AccountStore Current { get; private set; }
        public IEnumerable<WebAccount> Accounts { get { return accounts; } }
        internal IEnumerable<string> PendingIds { get { return pending; } }
        public bool Available { get; private set; }
        public bool CanAdd { get { return Available && accounts.Count < MaxAccounts && pending.Count + accounts.Count < MaxPending; } }

        public AccountStore(UsageDispatch usage)
        {
            this.usage = usage;
            Current = this;
            try { Load(Settings.Read(Setting)); Available = true; }
            catch (Exception)
            {
                accounts.Clear();
                pending.Clear();
            }
        }

        internal AccountStore(UsageDispatch usage, string json)
        {
            this.usage = usage;
            Load(json);
            Available = true;
        }

        void Load(string json)
        {
            if (json == null) return;
            var root = serializer.DeserializeObject(json) as Dictionary<string, object>;
            var storedAccounts = Json.Get(root, "accounts") as object[];
            var storedPending = Json.Get(root, "pending") as object[];
            if (storedAccounts == null || storedPending == null) throw new FormatException("invalid web accounts settings");
            var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var occupied = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (object entry in storedAccounts)
            {
                string id = ValidId(Json.Get(entry, "id") as string);
                if (id == null) continue;
                occupied.Add(id);
                if (accounts.Count == MaxAccounts) continue;
                string service = Json.Get(entry, "service") as string;
                string kind = Json.Get(entry, "kind") as string;
                if (kind == "cli" && service != "claude" && service != "chatgpt") continue;
                if (kind == "gemini" && service != "gemini") continue;
                if (kind != "cli" && kind != "gemini") continue;
                object rawEmail = Json.Get(entry, "email");
                string email = WebAccount.ValidEmail(rawEmail as string);
                if (rawEmail != null && email == null) continue;
                if (!ids.Add(id)) continue;
                accounts.Add(new WebAccount(id, service, email, usage));
            }
            foreach (object entry in storedPending)
            {
                if (pending.Count + accounts.Count == MaxPending) break;
                string value = entry as string;
                string kind, id;
                if (TryPendingKey(value, out kind, out id) && !occupied.Contains(id)) pending.Add(kind + ":" + id);
            }
        }

        static string ValidId(string id)
        {
            Guid value;
            return id != null && id.Length == 32 && Guid.TryParseExact(id, "N", out value)
                ? value.ToString("N") : null;
        }

        static bool TryPendingKey(string value, out string kind, out string id)
        {
            kind = null;
            id = null;
            if (value == null) return false;
            int separator = value.IndexOf(':');
            if (separator != 3 && separator != 6) return false;
            kind = value.Substring(0, separator);
            if (kind != "cli" && kind != "gemini") return false;
            id = ValidId(value.Substring(separator + 1));
            return id != null;
        }

        public static string CliDirectory(string id)
        {
            return ProfileDirectory("cli", id);
        }

        public static string GeminiDirectory(string id)
        {
            return ProfileDirectory("gemini", id);
        }

        static string ProfileDirectory(string kind, string id)
        {
            return AccountPaths.AppFolder(ProfileParts(kind, id));
        }

        internal static string[] ProfileParts(string kind, string id)
        {
            if (kind != "cli" && kind != "gemini") throw new IOException("invalid web profile kind");
            string name = ValidId(id);
            if (name == null) throw new IOException("invalid " + kind + " profile id");
            return new[] { kind, name };
        }

        public WebAccount Reserve(string service)
        {
            if (!CanAdd || (service != "claude" && service != "chatgpt" && service != "gemini"))
                throw new InvalidOperationException("cannot add web account");
            var account = new WebAccount(Guid.NewGuid().ToString("N"), service, null, usage);
            Save(accounts, pending.Concat(new[] { account.PendingKey }));
            pending.Add(account.PendingKey);
            return account;
        }

        public void Confirm(WebAccount account, string email)
        {
            string previous = account.Email;
            string current = WebAccount.ValidEmail(email);
            bool existing = accounts.Contains(account);
            if (account.Removed.IsCancellationRequested || (!existing && !pending.Contains(account.PendingKey)))
                throw new InvalidOperationException("account reservation is no longer active");
            if (existing && (current == null || current == previous)) return;
            account.SetEmail(current);
            try
            {
                var nextAccounts = existing ? accounts : accounts.Concat(new[] { account });
                Save(nextAccounts, pending.Where(key => key != account.PendingKey));
            }
            catch
            {
                account.SetEmail(previous);
                throw;
            }
            pending.Remove(account.PendingKey);
            if (!existing) accounts.Add(account);
        }

        public void Remove(WebAccount account)
        {
            if (!accounts.Contains(account)) throw new InvalidOperationException("account is no longer active");
            Save(accounts.Where(entry => entry != account), pending.Concat(new[] { account.PendingKey }));
            accounts.Remove(account);
            pending.Add(account.PendingKey);
            account.Removed.Cancel();
        }

        void Save(IEnumerable<WebAccount> nextAccounts, IEnumerable<string> nextPending)
        {
            string json = serializer.Serialize(new
            {
                accounts = nextAccounts.Select(account => new { id = account.Id, service = account.Service, email = account.Email, kind = account.Kind }).ToArray(),
                pending = nextPending.ToArray()
            });
            Settings.Write(Setting, json);
        }

        public async Task<bool> DeletePending(string key)
        {
            string kind, id;
            if (!pending.Contains(key) || !TryPendingKey(key, out kind, out id)
                || accounts.Any(account => account.Id == id)) return false;
            bool deleted = await Task.Run(() => AccountPaths.DeleteProfile(() => ProfileDirectory(kind, id)));
            if (!deleted) return false;
            try
            {
                Save(accounts, pending.Where(entry => entry != key));
                pending.Remove(key);
            }
            catch (Exception)
            {
                return false;
            }
            return true;
        }

        public async Task RetryPending(CancellationToken stopping)
        {
            foreach (string key in pending.ToArray())
            {
                if (stopping.IsCancellationRequested) return;
                await DeletePending(key);
            }
        }
    }
}
