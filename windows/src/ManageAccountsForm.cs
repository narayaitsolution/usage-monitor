using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;

namespace UsageMonitor
{
    sealed class ManageAccountsForm : DarkForm
    {
        readonly ListBox list;
        readonly Button up, down, delete, login;
        readonly Label hint;
        List<ProviderDef> accounts = new List<ProviderDef>();
        HashSet<ProviderDef> shown = new HashSet<ProviderDef>();
        Func<ProviderDef, string> detail;
        Point dragStart;
        ProviderDef dragged;
        int insertion = -1;
        public event Action<ProviderDef> Toggle, DeleteAccount, LoginAgain;
        public event Action<ProviderDef, int> MoveAccount;

        public ManageAccountsForm() : base(L.T("Atur akun", "Manage accounts"))
        {
            ClientSize = new Size(Sc(500), Sc(488));
            var title = new Label { Text = Text, Font = TitleFont, ForeColor = Fg, AutoSize = true,
                Location = new Point(Sc(18), Sc(16)) };
            Controls.Add(title);
            list = new ListBox { Location = new Point(Sc(18), Sc(48)), Size = new Size(Sc(464), Sc(336)),
                BackColor = Card, ForeColor = Fg, BorderStyle = BorderStyle.None, DrawMode = DrawMode.OwnerDrawFixed,
                ItemHeight = Sc(42), IntegralHeight = false, AllowDrop = true, AccessibleName = Text };
            Controls.Add(list);
            list.DrawItem += DrawRow;
            list.SelectedIndexChanged += delegate { UpdateActions(); };
            list.MouseDown += StartDrag;
            list.MouseMove += DragRow;
            list.DragOver += DragOverRow;
            list.DragLeave += delegate { SetInsertion(-1); };
            list.DragDrop += DropRow;
            list.KeyDown += delegate(object sender, KeyEventArgs args)
            {
                if (args.KeyCode == Keys.Space && Selected != null)
                {
                    if (Toggle != null) Toggle(Selected);
                    args.SuppressKeyPress = true;
                }
            };
            up = AddAction("▲", 18, 40, () => MoveSelected(-1));
            down = AddAction("▼", 66, 40, () => MoveSelected(1));
            up.AccessibleName = L.T("Naik", "Move up");
            down.AccessibleName = L.T("Turun", "Move down");
            login = AddAction(L.T("Login ulang…", "Sign in again…"), 116, 142,
                () => { if (Selected != null && LoginAgain != null) LoginAgain(Selected); });
            delete = AddAction(L.T("Hapus…", "Delete…"), 266, 106,
                () => { if (Selected != null && AccountOrder.MayDelete(Selected.Id, shown.Contains(Selected))
                    && DeleteAccount != null) DeleteAccount(Selected); });
            AddAction(L.T("Tutup", "Close"), 380, 102, Close);
            hint = new Label { Location = new Point(Sc(18), Sc(435)), Size = new Size(Sc(464), Sc(36)),
                ForeColor = Muted, Font = SmallFont };
            Controls.Add(hint);
            KeyDown += delegate(object sender, KeyEventArgs args)
            {
                if (args.Alt && (args.KeyCode == Keys.Up || args.KeyCode == Keys.Down))
                {
                    MoveSelected(args.KeyCode == Keys.Up ? -1 : 1);
                    args.SuppressKeyPress = true;
                }
            };
            UpdateActions();
        }

        Button AddAction(string text, int left, int width, Action action)
        {
            var button = new Button { Text = text, Location = new Point(Sc(left), Sc(394)),
                Size = new Size(Sc(width), Sc(32)), FlatStyle = FlatStyle.Flat, BackColor = Card,
                ForeColor = Fg, UseMnemonic = false };
            button.Click += delegate { action(); };
            button.Paint += delegate(object sender, PaintEventArgs args)
            {
                if (button.Enabled) return;
                var bounds = Rectangle.Inflate(button.ClientRectangle, -2, -2);
                using (var background = new SolidBrush(Card)) args.Graphics.FillRectangle(background, bounds);
                TextRenderer.DrawText(args.Graphics, button.Text, button.Font, bounds, Muted,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            };
            Controls.Add(button);
            return button;
        }

        ProviderDef Selected { get { return list.SelectedIndex < 0 ? null : accounts[list.SelectedIndex]; } }

        public void SetAccounts(IEnumerable<ProviderDef> providers, IEnumerable<ProviderDef> visible, Func<ProviderDef, string> describe)
        {
            var selected = Selected;
            var next = providers.ToList();
            shown = new HashSet<ProviderDef>(visible);
            detail = describe;
            if (!accounts.SequenceEqual(next))
            {
                list.BeginUpdate();
                list.Items.Clear();
                accounts = next;
                foreach (var account in accounts) list.Items.Add(account.MenuTitle);
                list.SelectedIndex = selected == null ? -1 : accounts.IndexOf(selected);
                if (list.SelectedIndex < 0 && accounts.Count > 0) list.SelectedIndex = 0;
                list.EndUpdate();
            }
            list.Invalidate();
            UpdateActions();
        }

        void UpdateActions()
        {
            if (up == null || down == null || delete == null || login == null || hint == null) return;
            var account = Selected;
            bool web = account != null && account.Id.StartsWith("web-", StringComparison.Ordinal);
            up.Enabled = account != null && list.SelectedIndex > 0;
            down.Enabled = account != null && list.SelectedIndex < accounts.Count - 1;
            login.Enabled = web;
            delete.Enabled = account != null && AccountOrder.MayDelete(account.Id, shown.Contains(account));
            if (account == null) hint.Text = "";
            else if (!web && account.Id != "router")
                hint.Text = L.T("Hilangkan centang untuk menyembunyikan aplikasi CLI.", "Untick to hide a CLI app.");
            else hint.Text = L.T("Hilangkan centang sebelum menghapus akun.", "Untick before deleting an account.");
        }

        void MoveSelected(int delta)
        {
            int target = list.SelectedIndex + delta;
            if (Selected != null && target >= 0 && target < accounts.Count && MoveAccount != null)
                MoveAccount(Selected, target);
        }

        void DrawRow(object sender, DrawItemEventArgs args)
        {
            if (args.Index < 0 || args.Index >= accounts.Count) return;
            var account = accounts[args.Index];
            bool selected = (args.State & DrawItemState.Selected) != 0;
            var bounds = args.Bounds;
            using (var brush = new SolidBrush(selected ? Color.FromArgb(60, 75, 96) : Card))
                args.Graphics.FillRectangle(brush, bounds);
            var box = new Rectangle(bounds.Left + Sc(8), bounds.Top + Sc(13), Sc(16), Sc(16));
            ControlPaint.DrawCheckBox(args.Graphics, box, shown.Contains(account) ? ButtonState.Checked : ButtonState.Normal);
            using (var brush = new SolidBrush(account.Accent))
                args.Graphics.FillEllipse(brush, bounds.Left + Sc(34), bounds.Top + Sc(15), Sc(12), Sc(12));
            var name = new Rectangle(bounds.Left + Sc(54), bounds.Top + Sc(4), bounds.Width - Sc(62), Sc(19));
            var sub = new Rectangle(name.X, bounds.Top + Sc(22), name.Width, Sc(16));
            string title = account.Id.StartsWith("web-", StringComparison.Ordinal) || account.Id == "router"
                ? account.Title : account.MenuTitle;
            TextRenderer.DrawText(args.Graphics, title, BoldFont, name, Fg, TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            TextRenderer.DrawText(args.Graphics, detail(account), SmallFont, sub, Muted, TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            if (selected && list.Focused) args.DrawFocusRectangle();
            using (var pen = new Pen(Accent, Sc(2)))
            {
                if (insertion == args.Index) args.Graphics.DrawLine(pen, bounds.Left, bounds.Top + 1, bounds.Right, bounds.Top + 1);
                if (insertion == accounts.Count && args.Index == accounts.Count - 1)
                    args.Graphics.DrawLine(pen, bounds.Left, bounds.Bottom - 2, bounds.Right, bounds.Bottom - 2);
            }
        }

        void StartDrag(object sender, MouseEventArgs args)
        {
            dragged = null;
            int index = list.IndexFromPoint(args.Location);
            if (args.Button != MouseButtons.Left || index < 0) return;
            var account = accounts[index];
            dragStart = args.Location;
            if (args.X < Sc(30))
            {
                if (Toggle != null) Toggle(account);
                return;
            }
            dragged = account;
        }

        void DragRow(object sender, MouseEventArgs args)
        {
            if (dragged == null || args.Button != MouseButtons.Left) return;
            if (Math.Abs(args.Y - dragStart.Y) < SystemInformation.DragSize.Height / 2 &&
                Math.Abs(args.X - dragStart.X) < SystemInformation.DragSize.Width / 2) return;
            list.DoDragDrop(dragged, DragDropEffects.Move);
            dragged = null;
            SetInsertion(-1);
        }

        void DragOverRow(object sender, DragEventArgs args)
        {
            if (dragged == null || !accounts.Contains(dragged) || !args.Data.GetDataPresent(typeof(ProviderDef))) return;
            args.Effect = DragDropEffects.Move;
            Point point = list.PointToClient(new Point(args.X, args.Y));
            if (point.Y < Sc(16) && list.TopIndex > 0) list.TopIndex--;
            if (point.Y > list.ClientSize.Height - Sc(16) &&
                list.TopIndex + list.ClientSize.Height / list.ItemHeight < accounts.Count) list.TopIndex++;
            int index = list.IndexFromPoint(point);
            if (index < 0) index = accounts.Count;
            else if (point.Y > list.GetItemRectangle(index).Top + list.ItemHeight / 2) index++;
            SetInsertion(index);
        }

        void SetInsertion(int index)
        {
            insertion = index;
            list.Invalidate();
        }

        void DropRow(object sender, DragEventArgs args)
        {
            int source = accounts.IndexOf(dragged);
            if (source < 0 || insertion < 0) return;
            int target = insertion > source ? insertion - 1 : insertion;
            list.SelectedIndex = source;
            if (MoveAccount != null) MoveAccount(dragged, target);
            SetInsertion(-1);
        }
    }
}
