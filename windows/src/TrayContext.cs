using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;

namespace UsageMonitor
{
    class TrayContext : ApplicationContext
    {
        const string RunKey = Settings.RunKey;
        const string RunName = Settings.RunName;
        const int RefreshMs = 5 * 60 * 1000;

        readonly NotifyIcon tray;
        readonly PopupForm popup;
        readonly ContextMenuStrip menu;
        ToolStripMenuItem cliMenu;
        ToolStripItem routerApi;
        ManageAccountsForm manage;
        List<string> order;
        readonly System.Windows.Forms.Timer timer;
        ToolStripMenuItem startupItem;
        readonly List<ToolStripMenuItem> providerItems = new List<ToolStripMenuItem>();
        readonly HashSet<string> hidden;   // providers the user unticked (new installs show by default)
        readonly Dictionary<string, ProviderStatus> data = new Dictionary<string, ProviderStatus>();
        readonly Dictionary<string, bool> alerted = new Dictionary<string, bool>();
        readonly HashSet<ProviderDef> invalidatedWebResults = new HashSet<ProviderDef>();
        readonly UsageDispatch webUsage;
        readonly AccountStore webAccounts;
        readonly CancellationTokenSource exiting = new CancellationTokenSource();
        List<ProviderDef> installed;
        IntPtr currentHIcon = IntPtr.Zero;
        DateTime? lastUpdated;
        bool busy, pendingRefresh, keepMenuOpen;
        AboutForm about;
        UpdateForm updateForm;
        DonorsForm donors;
        RouterForm router;
        ToolStripMenuItem webMenu;
        Form webLogin;
        WebAccount loginAccount;
        Func<Task> loginFinished;
        const string GeminiWarningSetting = "GeminiWarningAccepted";

        [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr h);

        public TrayContext()
        {
            hidden = LoadHidden();
            popup = new PopupForm();
            webUsage = new UsageDispatch(popup);
            webAccounts = new AccountStore(webUsage);
            order = AccountOrder.Apply(Settings.Get("ProviderOrder"), KnownIds());
            installed = OrderedInstalled();

            popup.RefreshRequested += delegate { RefreshAsync(); };
            popup.InfoRequested += delegate { ShowAbout(); };
            popup.DonorsRequested += delegate { ShowDonors(); };
            popup.ResetRequested += delegate { ResetBalanceBar(); };
            // The gear button opens the same menu as a right-click on the tray icon
            popup.SettingsRequested += delegate(Point p) { menu.Show(p, ToolStripDropDownDirection.BelowLeft); };

            menu = new ContextMenuStrip();
            BuildMenu();

            // Re-detect installed CLIs every time the menu opens
            menu.Opening += delegate
            {
                keepMenuOpen = false;
                installed = OrderedInstalled();
                BuildProviderItems();
                UpdateView();
            };
            // Keep the menu open while ticking provider checkboxes (multi-select)
            menu.ItemClicked += delegate(object s, ToolStripItemClickedEventArgs e) { keepMenuOpen = e.ClickedItem.Tag is ProviderDef; };
            menu.Closing += delegate(object s, ToolStripDropDownClosingEventArgs e)
            {
                if (e.CloseReason == ToolStripDropDownCloseReason.ItemClicked && keepMenuOpen) e.Cancel = true;
                else keepMenuOpen = false;
            };

            tray = new NotifyIcon();
            tray.ContextMenuStrip = menu;
            tray.Text = L.T("Usage Monitor - memuat...", "Usage Monitor - loading...");
            UpdateView();
            tray.Visible = true;
            tray.MouseClick += delegate(object s, MouseEventArgs e) { if (e.Button == MouseButtons.Left) TogglePopup(); };

            timer = new System.Windows.Forms.Timer { Interval = RefreshMs };
            timer.Tick += delegate
            {
                var current = OrderedInstalled();
                if (!installed.SequenceEqual(current))
                {
                    installed = current;
                    BuildProviderItems();
                    UpdateView();
                }
                RefreshAsync();
            };
            timer.Start();
            RefreshAsync();
            RetryWebCleanup();

            // Check GitHub for a newer version shortly after start up
            var once = new System.Windows.Forms.Timer { Interval = 4000 };
            once.Tick += delegate { once.Stop(); once.Dispose(); CheckUpdateInBackground(); };
            once.Start();
        }

        // ------------------------------------------------------------ menu & language
        /// Right-click menu (also opened by the gear button in the popup). Rebuilt when the language changes.
        void BuildMenu()
        {
            while (menu.Items.Count > 0) menu.Items[0].Dispose();
            providerItems.Clear();
            menu.Items.Add(L.T("Tampilkan usage", "Show usage"), null, delegate { TogglePopup(); });
            menu.Items.Add(L.T("Refresh sekarang", "Refresh now"), null, delegate { RefreshAsync(); });
            menu.Items.Add(new ToolStripSeparator());
            webMenu = new ToolStripMenuItem(L.T("Akun web", "Web accounts"));
            cliMenu = new ToolStripMenuItem(L.T("Aplikasi CLI", "CLI apps"));
            menu.Items.Add(webMenu);
            menu.Items.Add(cliMenu);
            routerApi = menu.Items.Add("Router API…", null, delegate { ShowRouter(); });
            menu.Items.Add(L.T("Atur akun…", "Manage accounts…"), null, delegate { ShowManage(); });
            KeepSubmenuOpen(webMenu);
            KeepSubmenuOpen(cliMenu);
            menu.Items.Add(new ToolStripSeparator());
            startupItem = new ToolStripMenuItem(L.T("Jalankan saat Windows start", "Run at Windows startup"), null, delegate { ToggleStartup(); });
            startupItem.Checked = IsStartupEnabled();
            menu.Items.Add(startupItem);
            menu.Items.Add(BuildLanguageMenu());
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(L.T("Donatur && donasi…", "Donors && donate…"), null, delegate { ShowDonors(); });
            menu.Items.Add(L.T("Tentang && update…", "About && update…"), null, delegate { ShowAbout(); });
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(L.T("Keluar", "Exit"), null, delegate { ExitApp(); });
            BuildProviderItems();
        }

        void KeepSubmenuOpen(ToolStripMenuItem root)
        {
            root.DropDown.ShowItemToolTips = true;
            root.DropDown.ItemClicked += delegate(object sender, ToolStripItemClickedEventArgs args)
            {
                keepMenuOpen = args.ClickedItem.Tag is ProviderDef;
            };
            root.DropDown.Closing += delegate(object sender, ToolStripDropDownClosingEventArgs args)
            {
                if (args.CloseReason == ToolStripDropDownCloseReason.ItemClicked && keepMenuOpen) args.Cancel = true;
            };
        }

        void BuildWebMenuItems()
        {
            AddBrowserLoginItem("claude", "Claude");
            AddBrowserLoginItem("chatgpt", "ChatGPT");
            AddBrowserLoginItem("gemini", "Gemini");
            webMenu.DropDownItems.Add(new ToolStripSeparator());
            if (!webAccounts.Available)
                webMenu.DropDownItems.Add(L.T("Pengaturan akun tidak dapat dibaca", "Could not read account settings")).Enabled = false;
        }

        void AddBrowserLoginItem(string service, string title)
        {
            var login = webMenu.DropDownItems.Add(title + "…", null,
                delegate { ShowWebLogin(service, null); });
            bool installed = BrowserLoginAvailable(service);
            login.Enabled = installed && webAccounts.CanAdd;
            if (!installed)
            {
                string hint = BrowserLoginMissing(service);
                login.ToolTipText = hint;
                login.AccessibleDescription = hint;
            }
        }

        static bool BrowserLoginAvailable(string service)
        {
            return service == "gemini" ? GeminiSecretScanner.AgyExePath() != null : CliProcess.Find(service) != null;
        }

        static string BrowserLoginMissing(string service)
        {
            return service == "gemini" ? L.T("agy belum terpasang", "agy is not installed")
                : L.T("CLI belum terpasang", "CLI missing");
        }

        void ShowWebLogin(string service, WebAccount existing)
        {
            if (!BrowserLoginAvailable(service))
            {
                ShowWebError(BrowserLoginMissing(service));
                return;
            }
            popup.Hide();
            if (webLogin != null)
            {
                webLogin.Activate();
                return;
            }
            if (service == "gemini" && existing == null && !AcceptGeminiWarning()) return;
            WebAccount account;
            try { account = existing ?? webAccounts.Reserve(service); }
            catch (Exception)
            {
                ShowWebError(L.T("Akun tidak dapat dibuat.", "Could not create account."));
                return;
            }
            loginAccount = account;
            if (service == "gemini") ShowGeminiLogin(account, existing == null);
            else ShowCliLogin(account, existing == null);
        }

        bool AcceptGeminiWarning()
        {
            if (Settings.Get(GeminiWarningSetting) == "1") return true;
            string warning = L.T(
                "Login dengan akun Google melalui cara ini dapat melanggar ketentuan Google dan membuat akun ditangguhkan. Lanjutkan hanya jika Anda siap kehilangan akun ini.",
                "Signing in to a Google account this way may breach Google's terms and get the account suspended. Continue only with an account you can afford to lose.");
            if (MessageBox.Show(manage, warning, AppInfo.Name, MessageBoxButtons.YesNo, MessageBoxIcon.Warning,
                MessageBoxDefaultButton.Button2) != DialogResult.Yes) return false;
            Settings.Set(GeminiWarningSetting, "1");
            return true;
        }

        void ShowCliLogin(WebAccount account, bool newAccount)
        {
            var form = new CliLoginForm(account, newAccount, () => webUsage.WaitForProfile(account),
                () => DeleteWebProfile(account.PendingKey), () => webAccounts.Confirm(account, account.Email));
            ShowLogin(account, form, () => form.SignedIn, () => form.Finished);
        }

        void ShowGeminiLogin(WebAccount account, bool newAccount)
        {
            var form = new GeminiLoginForm(account, newAccount, webUsage,
                () => DeleteWebProfile(account.PendingKey), email => webAccounts.Confirm(account, email));
            ShowLogin(account, form, () => form.SignedIn, () => form.Finished);
        }

        void ShowLogin(WebAccount account, Form form, Func<bool> signedIn, Func<Task> finished)
        {
            account.SigningIn = true;
            invalidatedWebResults.Add(account.Provider);
            webLogin = form;
            loginFinished = finished;
            form.FormClosed += async delegate
            {
                webLogin = null;
                loginFinished = null;
                loginAccount = null;
                account.SigningIn = false;
                if (!signedIn() || exiting.IsCancellationRequested) return;
                ClearWebCache(account.Provider.Id);
                Task forceFetch = account.Service == "gemini" ? webUsage.ForceGeminiFetch(account) : null;
                WebAccountsChanged();
                if (forceFetch != null) await forceFetch;
            };
            form.Show();
        }

        async void RemoveWebAccount(WebAccount account)
        {
            if (!webAccounts.Accounts.Contains(account) || !AccountOrder.MayDelete(account.Provider.Id, Shown().Contains(account.Provider))) return;
            popup.Hide();
            if (MessageBox.Show(manage, L.T("Hapus akun dan data login untuk ", "Remove account and sign-in data for ") + account.Label + "?",
                AppInfo.Name, MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
            if (!webAccounts.Accounts.Contains(account) || !AccountOrder.MayDelete(account.Provider.Id, Shown().Contains(account.Provider))) return;
            try { webAccounts.Remove(account); }
            catch (Exception)
            {
                ShowWebError(L.T("Akun tidak dapat dihapus.", "Could not remove account."));
                return;
            }
            ClearWebCache(account.Provider.Id);
            if (hidden.Remove(account.Provider.Id)) SaveHidden();
            order.Remove(account.Provider.Id);
            installed = OrderedInstalled();
            BuildProviderItems();
            UpdateView();
            if (loginAccount == account)
            {
                var finished = loginFinished();
                webLogin.Close();
                if (finished != null) await finished;
            }
            await webUsage.WaitForProfile(account);
            if (account.Service == "gemini") await webUsage.RevokeGemini(account);
            await DeleteWebProfile(account.PendingKey);
        }

        async Task DeleteWebProfile(string pendingKey)
        {
            bool cleared = await webAccounts.DeletePending(pendingKey);
            if (!cleared && !exiting.IsCancellationRequested)
                ShowWebError(L.T("Pembersihan profil belum selesai. Dicoba lagi saat aplikasi dibuka.",
                    "Profile cleanup is pending. It will retry on next launch."));
        }

        async void RetryWebCleanup()
        {
            await webAccounts.RetryPending(exiting.Token);
        }

        static void ShowWebError(string message)
        {
            MessageBox.Show(message, AppInfo.Name, MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }

        void ClearWebCache(string id)
        {
            data.Remove(id);
            nextAllowed.Remove(id);
            backoffMin.Remove(id);
            foreach (string key in alerted.Keys.Where(key => key.StartsWith(id + "#", StringComparison.Ordinal)).ToArray())
                alerted.Remove(key);
        }

        void WebAccountsChanged()
        {
            if (exiting.IsCancellationRequested) return;
            installed = OrderedInstalled();
            BuildProviderItems();
            UpdateView();
            RefreshAsync();
        }

        ToolStripMenuItem BuildLanguageMenu()
        {
            var root = new ToolStripMenuItem(L.T("Bahasa", "Language"));
            string sys = L.SystemIsIndonesian ? "Bahasa Indonesia" : "English";
            string[][] choices =
            {
                new[] { "", L.T("Ikuti sistem", "Follow system") + " (" + sys + ")" },
                new[] { "id", "Bahasa Indonesia" },
                new[] { "en", "English" },
            };
            foreach (string[] c in choices)
            {
                string code = c[0];
                var item = new ToolStripMenuItem(c[1]) { Checked = L.Choice == code };
                item.Click += delegate { SetLanguage(code); };
                root.DropDownItems.Add(item);
            }
            return root;
        }

        void SetLanguage(string code)
        {
            if (L.Choice == code) return;
            bool wasId = L.Id;
            L.SetChoice(code);
            BuildMenu();
            if (L.Id == wasId) return;
            // Reopen windows in the new language; texts from the last fetch are redone by a refresh
            if (manage != null && !manage.IsDisposed) { manage.Close(); ShowManage(); }
            if (router != null && !router.IsDisposed) { router.Close(); router = null; }
            if (about != null && !about.IsDisposed) { about.Close(); about = null; }
            if (donors != null && !donors.IsDisposed) { donors.Close(); donors = null; }
            if (updateForm != null && !updateForm.IsDisposed)
            {
                ReleaseInfo r = updateForm.Release;
                if (!updateForm.Busy) { updateForm.Close(); ShowUpdate(r); }
            }
            foreach (var st in data.Values) st.Note = null;
            UpdateView();
            RefreshAsync();
        }

        void ShowRouter()
        {
            popup.Hide();
            if (router == null || router.IsDisposed)
            {
                router = new RouterForm();
                router.Changed += delegate { RouterChanged(); };
            }
            router.Show();
            router.Activate();
        }

        /// Router saved or removed: forget the old data and back-off, then fetch again.
        void RouterChanged()
        {
            var def = Providers.All.First(d => d.Id == "router");
            def.Title = RouterConfig.Title;
            data.Remove(def.Id);
            nextAllowed.Remove(def.Id);
            backoffMin.Remove(def.Id);
            hidden.Remove(def.Id);
            SaveHidden();
            installed = OrderedInstalled();
            BuildProviderItems();
            UpdateView();
            RefreshAsync();
        }

        void ResetBalanceBar()
        {
            popup.Hide();
            if (MessageBox.Show(L.T("Reset bar saldo ke 0%? Pemakaian dihitung mulai sekarang. Lakukan ini setelah top up.",
                                    "Reset the balance bar to 0%? Spending is counted from now on. Do this after a top up."),
                                AppInfo.Name, MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
            RouterConfig.ResetBalanceBar();
            data.Remove("router");
            UpdateView();
            RefreshAsync();
        }

        void ShowDonors()
        {
            popup.Hide();
            if (donors == null || donors.IsDisposed) donors = new DonorsForm();
            donors.Show();
            donors.Activate();
        }

        // ------------------------------------------------------------ update & about
        void CheckUpdateInBackground()
        {
            ThreadPool.QueueUserWorkItem(delegate
            {
                ReleaseInfo r;
                try { r = Updater.FetchLatest(); }
                catch { return; } // offline or GitHub unavailable: try again next start
                if (!Updater.IsNewer(r) || Updater.IsSkipped(r)) return;
                try { popup.BeginInvoke((MethodInvoker)delegate { ShowUpdate(r); }); } catch { }
            });
        }

        void ShowUpdate(ReleaseInfo r)
        {
            if (updateForm != null && !updateForm.IsDisposed)
            {
                if (Updater.Compare(updateForm.Release.Version, r.Version) == 0) { updateForm.Activate(); return; }
                updateForm.Close();
            }
            updateForm = new UpdateForm(r);
            updateForm.ExitRequested += delegate { ExitApp(); };
            updateForm.Show();
            updateForm.Activate();
        }

        void ShowAbout()
        {
            popup.Hide();
            if (about == null || about.IsDisposed)
            {
                about = new AboutForm();
                about.UpdateFound += delegate(ReleaseInfo r) { about.Close(); ShowUpdate(r); };
            }
            about.Show();
            about.Activate();
        }

        // ------------------------------------------------------------ provider selection
        /// Installed providers that are ticked. Never empty.
        List<ProviderDef> Shown()
        {
            var list = installed.Where(d => !hidden.Contains(d.Id)).ToList();
            if (list.Count > 0) return list;
            var first = KnownIds().Select(id => installed.FirstOrDefault(d => d.Id == id)).First(d => d != null);
            return new List<ProviderDef> { first };
        }

        IEnumerable<string> KnownIds()
        {
            return Providers.All.Select(d => d.Id).Concat(webAccounts.Accounts.Select(a => a.Provider.Id));
        }

        List<ProviderDef> OrderedInstalled()
        {
            var available = Providers.Installed();
            order = AccountOrder.Apply(string.Join(",", order), KnownIds());
            return available.OrderBy(d => order.IndexOf(d.Id)).ToList();
        }

        void MoveProvider(ProviderDef def, int target)
        {
            var visible = installed.Select(d => d.Id).ToList();
            var next = AccountOrder.Move(order, visible, def.Id, target);
            if (order.SequenceEqual(next)) return;
            try { Settings.Write("ProviderOrder", string.Join(",", next)); }
            catch (Exception)
            {
                ShowWebError(L.T("Urutan akun tidak dapat disimpan.", "Could not save account order."));
                return;
            }
            order = next;
            installed = installed.OrderBy(d => order.IndexOf(d.Id)).ToList();
            BuildProviderItems();
            UpdateView();
        }

        void BuildProviderItems()
        {
            foreach (var it in providerItems) it.Dispose();
            providerItems.Clear();
            foreach (var root in new[] { webMenu, cliMenu })
                while (root.DropDownItems.Count > 0) root.DropDownItems[0].Dispose();
            BuildWebMenuItems();
            var shown = Shown();
            foreach (var def in installed)
            {
                var item = new ToolStripMenuItem(def.MenuTitle) { Tag = def, Checked = shown.Contains(def) };
                item.Click += delegate { ToggleProvider(def); };
                providerItems.Add(item);
                if (def.Id.StartsWith("web-", StringComparison.Ordinal)) webMenu.DropDownItems.Add(item);
                else if (def.Id == "router") menu.Items.Insert(menu.Items.IndexOf(routerApi), item);
                else cliMenu.DropDownItems.Add(item);
            }
        }

        void ShowManage()
        {
            popup.Hide();
            if (manage == null || manage.IsDisposed)
            {
                manage = new ManageAccountsForm();
                manage.Toggle += ToggleProvider;
                manage.MoveAccount += MoveProvider;
                manage.DeleteAccount += DeleteAccount;
                manage.LoginAgain += d =>
                {
                    var account = webAccounts.Accounts.FirstOrDefault(a => a.Provider == d);
                    if (account != null) ShowWebLogin(account.Service, account);
                };
            }
            UpdateManage();
            manage.Show();
            manage.Activate();
        }

        void UpdateManage()
        {
            if (manage == null || manage.IsDisposed) return;
            manage.SetAccounts(installed, Shown(), d =>
            {
                var account = webAccounts.Accounts.FirstOrDefault(a => a.Provider == d);
                return account == null ? (d.Id == "router" ? "API" : "CLI") : account.Email ?? L.T("Akun web", "Web account");
            });
        }

        void DeleteAccount(ProviderDef def)
        {
            if (!installed.Contains(def) || !AccountOrder.MayDelete(def.Id, Shown().Contains(def))) return;
            var account = webAccounts.Accounts.FirstOrDefault(a => a.Provider == def);
            if (account != null) { RemoveWebAccount(account); return; }
            if (def.Id != "router") return;
            if (MessageBox.Show(manage, L.T("Hapus konfigurasi router?", "Remove router configuration?"),
                AppInfo.Name, MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
            if (!AccountOrder.MayDelete(def.Id, Shown().Contains(def))) return;
            if (!RouterConfig.Configured || !RouterForm.RemoveConfiguration(manage)) return;
            if (router != null && !router.IsDisposed) router.Close();
            RouterChanged();
        }

        void ToggleProvider(ProviderDef def)
        {
            if (!installed.Contains(def)) return;
            var shown = Shown();
            if (shown.Contains(def))
            {
                if (shown.Count == 1) { System.Media.SystemSounds.Beep.Play(); return; }
                hidden.Add(def.Id);
            }
            else
            {
                foreach (var previous in shown) hidden.Remove(previous.Id);
                hidden.Remove(def.Id);
            }
            SaveHidden();
            shown = Shown();
            foreach (var it in providerItems) it.Checked = shown.Contains((ProviderDef)it.Tag);
            UpdateView();
        }

        HashSet<string> LoadHidden()
        {
            var set = new HashSet<string>();
            string v = Settings.Get("HiddenProviders");
            if (!string.IsNullOrEmpty(v)) foreach (string id in v.Split(',')) set.Add(id.Trim());
            return set;
        }

        void SaveHidden()
        {
            Settings.Set("HiddenProviders", string.Join(",", hidden.ToArray()));
        }

        // ------------------------------------------------------------ popup & refresh
        void TogglePopup()
        {
            if (popup.Visible) { popup.Hide(); return; }
            if (popup.JustHidden()) return; // click on tray icon closed it via Deactivate
            popup.SetData(Shown(), data, lastUpdated, busy);
            popup.ShowNearTray();
            if (!busy && (!lastUpdated.HasValue || (DateTime.Now - lastUpdated.Value).TotalSeconds > 60))
                RefreshAsync();
        }

        // Back-off after HTTP 429: skip that provider for 5, 10, 20, then max 30 minutes.
        readonly Dictionary<string, DateTime> nextAllowed = new Dictionary<string, DateTime>();
        readonly Dictionary<string, int> backoffMin = new Dictionary<string, int>();

        bool CanFetch(ProviderDef d)
        {
            DateTime t;
            return !nextAllowed.TryGetValue(d.Id, out t) || DateTime.Now >= t;
        }

        void Store(ProviderDef d, ProviderStatus r)
        {
            ProviderStatus prev = Get(d);
            if (r.RateLimited)
            {
                int prevMin;
                backoffMin.TryGetValue(d.Id, out prevMin);
                int min = prevMin == 0 ? 5 : Math.Min(30, prevMin * 2);
                backoffMin[d.Id] = min;
                DateTime retry = DateTime.Now.AddMinutes(min);
                nextAllowed[d.Id] = retry;
                if (prev != null && prev.Error == null)
                {
                    // keep showing the last good data
                    prev.Note = L.T("Dibatasi server (429) · data ", "Rate limited (429) · data ") + prev.FetchedAt.ToString("HH:mm")
                                + L.T(" · coba lagi ", " · retry ") + retry.ToString("HH:mm");
                    return;
                }
                r.Error = L.T("Dibatasi server (429). Dicoba lagi ", "Rate limited by the server (429). Retrying at ") + retry.ToString("HH:mm") + ".";
            }
            else if (r.KeepPrevious && prev != null && prev.Error == null)
            {
                // soft error (e.g. expired token): keep showing the last good data
                prev.Note = r.Error + L.T(" · data ", " · data from ") + prev.FetchedAt.ToString("HH:mm");
                return;
            }
            else
            {
                backoffMin.Remove(d.Id);
                nextAllowed.Remove(d.Id);
                r.FetchedAt = DateTime.Now;
            }
            data[d.Id] = r;
        }

        void RefreshAsync()
        {
            if (exiting.IsCancellationRequested) return;
            if (busy) { pendingRefresh = true; return; }
            var defs = Shown().Where(CanFetch).ToList();
            if (defs.Count == 0) { UpdateView(); return; } // everything is backing off
            busy = true;
            pendingRefresh = false;
            invalidatedWebResults.Clear();
            popup.SetData(Shown(), data, lastUpdated, true);
            ThreadPool.QueueUserWorkItem(delegate
            {
                var threads = new List<Thread>();
                foreach (var d in defs)
                {
                    var def = d;
                    var t = new Thread(() => { PublishResult(def, def.Fetch()); }) { IsBackground = true };
                    threads.Add(t);
                    t.Start();
                }
                foreach (var t in threads) t.Join();
                try
                {
                    popup.BeginInvoke((MethodInvoker)delegate
                    {
                        if (exiting.IsCancellationRequested) return;
                        lastUpdated = DateTime.Now;
                        busy = false;
                        UpdateView();
                        if (pendingRefresh) RefreshAsync();
                    });
                }
                catch { busy = false; }
            });
        }

        /// Shows each result as it arrives, so a slow web account does not hold back the others.
        void PublishResult(ProviderDef provider, ProviderStatus status)
        {
            try { popup.BeginInvoke((MethodInvoker)delegate { ApplyResult(provider, status); }); }
            catch (InvalidOperationException) { } // the popup closed: the app is exiting
        }

        void ApplyResult(ProviderDef provider, ProviderStatus status)
        {
            if (exiting.IsCancellationRequested) return;
            if (provider.Id.StartsWith("web-", StringComparison.Ordinal))
            {
                if (!provider.Installed() || invalidatedWebResults.Contains(provider)
                    || webAccounts.Accounts.Any(account => account.Provider == provider && account.SigningIn)) return;
                if (UpdateWebEmail(provider, status))
                    foreach (var item in providerItems.Where(item => item.Tag == provider)) item.Text = provider.MenuTitle;
            }
            if (provider.Id == "router" && !installed.Contains(provider)) return;
            Store(provider, status);
            UpdateView();
            CheckAlerts(provider);
        }

        bool UpdateWebEmail(ProviderDef provider, ProviderStatus status)
        {
            if (status.Error != null) return false;
            var account = webAccounts.Accounts.First(entry => entry.Provider == provider);
            string previous = account.Email;
            try { webAccounts.Confirm(account, status.Account); }
            catch (Exception)
            {
                status.Note = L.T("Email akun tidak dapat disimpan.", "Could not save account email.");
                return false;
            }
            return previous != account.Email;
        }

        void UpdateView()
        {
            var defs = Shown();
            SetIcon(defs);
            tray.Text = Truncate(string.Join("\n", defs.Select(d => TipLine(d)).ToArray()), 63);
            popup.SetData(defs, data, lastUpdated, busy);
            UpdateManage();
        }

        ProviderStatus Get(ProviderDef d)
        {
            ProviderStatus s;
            return data.TryGetValue(d.Id, out s) ? s : null;
        }

        void CheckAlerts(ProviderDef d)
        {
            var p = Get(d);
            if (p == null || p.Error != null) return;
            var rows = p.Rows();
            for (int i = 0; i < rows.Count; i++) CheckAlert(d, i, rows[i]);
        }

        // Keyed by row position, not label, so switching the language doesn't repeat an alert
        void CheckAlert(ProviderDef d, int index, UsageWindow w)
        {
            string label = w.Label;
            string key = d.Id + "#" + index;
            bool high = w.Percent.HasValue && w.Percent.Value >= 90;
            bool was;
            alerted.TryGetValue(key, out was);
            if (high && !was)
                tray.ShowBalloonTip(5000, L.T("Usage " + d.Title + " tinggi", d.Title + " usage is high"),
                    d.Title + " " + label + ": " + Math.Round(w.Percent.Value) + L.T("% terpakai. ", "% used. ") + PopupForm.ResetText(w.ResetAt),
                    ToolTipIcon.Warning);
            alerted[key] = high;
        }

        string TipLine(ProviderDef d)
        {
            var p = Get(d);
            if (p == null) return d.Short + L.T(": memuat...", ": loading...");
            if (p.Error != null) return d.Short + ": error";
            if (p.FixedRows) return d.Short + " 5h " + Pct(p.Five.Percent) + " | 7d " + Pct(p.Week.Percent);
            var rows = p.Rows();
            if (d.Id == "router")
                return d.Short + (rows.Count == 0 ? ": OK" : " " + string.Join(" | ", rows.Take(2).Select(r => Pct(r.Percent)).ToArray()));
            return d.Short + (rows.Count == 0 ? " -" : " 7d " + Pct(rows[0].Percent)
                              + (rows.Count > 1 ? " | " + Pct(rows[1].Percent) : ""));
        }

        /// Bars of one provider in the tray icon: 5h & 7d, or the first two limits (Antigravity: one per model group).
        List<double?> IconValues(ProviderDef d, out bool err)
        {
            var st = Get(d);
            err = st != null && st.Error != null;
            var v = new List<double?>();
            if (st == null || err) { v.Add(null); v.Add(null); return v; }
            if (st.FixedRows) { v.Add(st.Five.Percent); v.Add(st.Week.Percent); return v; }
            foreach (var r in st.Rows()) { if (v.Count < 2) v.Add(r.Percent); }
            if (v.Count == 0) v.Add(null);
            return v;
        }

        static string Pct(double? v) { return v.HasValue ? Math.Round(v.Value) + "%" : "-"; }
        static string Truncate(string s, int n) { return s.Length <= n ? s : s.Substring(0, n); }

        // ------------------------------------------------------------ tray icon
        // Two bars (5h, 7d) per shown provider, stacked in menu order.
        void SetIcon(List<ProviderDef> defs)
        {
            Size sz = SystemInformation.SmallIconSize;
            using (var bmp = new Bitmap(sz.Width, sz.Height))
            {
                using (var g = Graphics.FromImage(bmp))
                {
                    g.Clear(Color.Transparent);
                    g.SmoothingMode = SmoothingMode.None;
                    float u = sz.Height / 16f;
                    var groups = new List<List<double?>>();
                    var errs = new List<bool>();
                    int bars = 0;
                    foreach (var d in defs)
                    {
                        bool err;
                        var v = IconValues(d, out err);
                        groups.Add(v); errs.Add(err); bars += v.Count;
                    }
                    int n = groups.Count;
                    int gap = Math.Max(1, (int)Math.Round(u)), groupGap = Math.Max(1, (int)Math.Round(2 * u));
                    if (bars > sz.Height)
                    {
                        foreach (var group in groups) if (group.Count > 1) group.RemoveAt(1);
                        bars = n;
                    }
                    if (bars > 4) groupGap = gap;
                    if (bars + (bars - n) * gap + (n - 1) * groupGap > sz.Height) groupGap = 0;
                    if (bars + (bars - n) * gap > sz.Height) gap = 0;
                    int fixedSpace = (bars - n) * gap + (n - 1) * groupGap;
                    int barH = Math.Max(1, (sz.Height - fixedSpace) / bars);
                    int y = Math.Max(0, (sz.Height - (bars * barH + fixedSpace)) / 2);
                    for (int i = 0; i < n; i++)
                    {
                        for (int j = 0; j < groups[i].Count; j++)
                        {
                            if (j > 0) y += gap;
                            DrawBar(g, groups[i][j], errs[i], y, sz.Width, barH);
                            y += barH;
                        }
                        y += groupGap;
                    }
                }
                IntPtr h = bmp.GetHicon();
                Icon old = tray.Icon;
                tray.Icon = Icon.FromHandle(h);
                if (old != null) old.Dispose();
                if (currentHIcon != IntPtr.Zero) DestroyIcon(currentHIcon);
                currentHIcon = h;
            }
        }

        static void DrawBar(Graphics g, double? pct, bool err, int y, int width, int h)
        {
            using (var track = new SolidBrush(err ? Color.FromArgb(200, 120, 40, 40) : Color.FromArgb(150, 90, 90, 90)))
                g.FillRectangle(track, 0, y, width, h);
            if (!pct.HasValue) return;
            double v = Math.Max(0, Math.Min(100, pct.Value));
            float w = (float)(width * v / 100.0);
            if (v > 0 && w < 1) w = 1;
            using (var b = new SolidBrush(PopupForm.LevelColor(v, Color.Empty)))
                g.FillRectangle(b, 0, y, w, h);
        }

        // ------------------------------------------------------------ startup & exit
        bool IsStartupEnabled()
        {
            using (var k = Registry.CurrentUser.OpenSubKey(RunKey))
                return k != null && k.GetValue(RunName) != null;
        }

        void ToggleStartup()
        {
            using (var k = Registry.CurrentUser.CreateSubKey(RunKey))
            {
                if (IsStartupEnabled()) k.DeleteValue(RunName, false);
                else k.SetValue(RunName, "\"" + Application.ExecutablePath + "\"");
            }
            startupItem.Checked = IsStartupEnabled();
        }

        async void ExitApp()
        {
            if (exiting.IsCancellationRequested) return;
            exiting.Cancel();
            timer.Stop();
            var finished = loginFinished == null ? null : loginFinished();
            if (webLogin != null) webLogin.Close();
            await webUsage.Stop();
            if (finished != null) await finished;
            if (about != null && !about.IsDisposed) about.Close();
            if (updateForm != null && !updateForm.IsDisposed) updateForm.Close();
            if (donors != null && !donors.IsDisposed) donors.Close();
            if (router != null && !router.IsDisposed) router.Close();
            tray.Visible = false;
            tray.Dispose();
            if (currentHIcon != IntPtr.Zero) DestroyIcon(currentHIcon);
            popup.Close();
            ExitThread();
        }
    }
}
