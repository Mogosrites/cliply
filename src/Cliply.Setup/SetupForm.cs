using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

namespace Cliply.Setup;

/// <summary>Installer window – dark, minimal, matching Cliply's look.</summary>
internal sealed class SetupForm : Form
{
    private static readonly Color Back = Color.FromArgb(27, 27, 33);
    private static readonly Color Surface = Color.FromArgb(38, 38, 46);
    private static readonly Color TextColor = Color.FromArgb(242, 242, 245);
    private static readonly Color Secondary = Color.FromArgb(168, 168, 179);
    private static readonly Color Accent = Color.FromArgb(124, 92, 255);

    private readonly TextBox _folder = new();
    private readonly FlatCheck _desktop = new() { Text = Installer.Text("Desktop-Verknüpfung erstellen", "Create desktop shortcut"), Checked = Installer.DefaultDesktopShortcut };
    private readonly FlatCheck _autostart = new() { Text = Installer.Text("Mit Windows starten (im Hintergrund)", "Start with Windows (in background)"), Checked = Installer.DefaultAutostart };
    private readonly FlatCheck _launch = new() { Text = Installer.Text("Cliply nach der Installation starten", "Launch Cliply after installation"), Checked = true };
    private readonly RoundButton _install = new() { Text = Installer.Text("Installieren", "Install"), Primary = true };
    private readonly RoundButton _cancel = new() { Text = Installer.Text("Abbrechen", "Cancel") };
    private readonly RoundButton _browse = new() { Text = Installer.Text("Ändern …", "Change …") };
    private readonly ProgressLine _progress = new();
    private readonly Label _status = new();
    private bool _done;

    public SetupForm()
    {
        Text = "Cliply Setup";
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        AutoScaleMode = AutoScaleMode.Dpi;
        BackColor = Back;
        ForeColor = TextColor;
        Font = new Font("Segoe UI", 10f);
        ClientSize = new Size(620, 430);
        Icon = Icon.ExtractAssociatedIcon(Environment.ProcessPath!);

        var logo = new PictureBox { Size = new Size(64, 64), Location = new Point(36, 32), SizeMode = PictureBoxSizeMode.Zoom };
        using (var s = typeof(SetupForm).Assembly.GetManifestResourceStream("logo.png")) if (s != null) logo.Image = Image.FromStream(s);
        var title = new Label { Text = "Cliply", Font = new Font("Segoe UI Semibold", 22f), AutoSize = true, Location = new Point(112, 30) };
        var subtitle = new Label
        {
            Text = Installer.Text($"Instant Replay für Windows · Version {Installer.Version}", $"Instant replay for Windows · version {Installer.Version}"),
            ForeColor = Secondary, AutoSize = true, Location = new Point(115, 72),
        };

        var folderLabel = new Label { Text = Installer.Text("Installationsordner", "Install location"), ForeColor = Secondary, AutoSize = true, Location = new Point(36, 128) };
        _folder.Text = Installer.DefaultFolder;
        _folder.ReadOnly = true;
        _folder.BorderStyle = BorderStyle.None;
        _folder.BackColor = Surface;
        _folder.ForeColor = TextColor;
        var folderBox = new Panel { BackColor = Surface, Location = new Point(36, 152), Size = new Size(420, 36), Padding = new Padding(10, 8, 10, 6) };
        _folder.Dock = DockStyle.Fill;
        folderBox.Controls.Add(_folder);
        _browse.Location = new Point(468, 152);
        _browse.Size = new Size(116, 36);
        _browse.Click += (_, _) => Browse();

        _desktop.Location = new Point(36, 210);
        _autostart.Location = new Point(36, 244);
        _launch.Location = new Point(36, 278);
        foreach (var c in new[] { _desktop, _autostart, _launch }) c.Size = new Size(520, 28);

        var hint = new Label
        {
            Text = Installer.Text("Keine Administratorrechte nötig. Deine Clips werden in „Videos\\Cliply“ gespeichert.",
                                  "No administrator rights needed. Clips are saved to “Videos\\Cliply”."),
            ForeColor = Secondary, AutoSize = false, Size = new Size(548, 22), Location = new Point(36, 316),
        };

        _progress.Location = new Point(36, 352);
        _progress.Size = new Size(548, 4);
        _progress.Visible = false;
        _status.Location = new Point(36, 372);
        _status.Size = new Size(320, 40);
        _status.ForeColor = Secondary;

        _cancel.Location = new Point(352, 372);
        _cancel.Size = new Size(110, 38);
        _cancel.Click += (_, _) => Close();
        _install.Location = new Point(474, 372);
        _install.Size = new Size(110, 38);
        _install.Click += async (_, _) => await InstallAsync();

        Controls.AddRange([logo, title, subtitle, folderLabel, folderBox, _browse, _desktop, _autostart, _launch, hint, _progress, _status, _cancel, _install]);
        AcceptButton = _install;
        CancelButton = _cancel;

        if (!Installer.HasPayload)
        {
            _status.Text = Installer.Text("Diese Setup-Datei enthält keine Programmdaten.", "This setup contains no program files.");
            _install.Enabled = false;
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        int dark = 1;
        DwmSetWindowAttribute(Handle, 20, ref dark, sizeof(int)); // immersive dark title bar
    }

    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    private void Browse()
    {
        using var dlg = new FolderBrowserDialog { SelectedPath = Path.GetDirectoryName(_folder.Text) ?? "", UseDescriptionForTitle = true, Description = Installer.Text("Installationsordner wählen", "Choose install location") };
        if (dlg.ShowDialog(this) == DialogResult.OK)
        {
            string p = dlg.SelectedPath;
            _folder.Text = Path.GetFileName(p).Equals("Cliply", StringComparison.OrdinalIgnoreCase) ? p : Path.Combine(p, "Cliply");
        }
    }

    private async Task InstallAsync()
    {
        if (_done)
        {
            if (_launch.Checked) StartCliply();
            Close();
            return;
        }
        _install.Enabled = _cancel.Enabled = _browse.Enabled = false;
        _progress.Visible = true;
        _status.ForeColor = Secondary;
        var options = new InstallOptions(_folder.Text, _desktop.Checked, _autostart.Checked, _launch.Checked);
        var progress = new Progress<(double Fraction, string Text)>(p => { _progress.Value = p.Fraction; _status.Text = p.Text; });
        try
        {
            await Task.Run(() => Installer.Install(options, progress));
            _done = true;
            _status.ForeColor = Color.FromArgb(61, 214, 140);
            _install.Text = _launch.Checked ? Installer.Text("Starten", "Launch") : Installer.Text("Fertig", "Done");
            _install.Enabled = true;
            _cancel.Visible = false;
        }
        catch (Exception ex)
        {
            _status.ForeColor = Color.FromArgb(255, 99, 112);
            _status.Text = Installer.Text("Fehler: ", "Error: ") + ex.Message;
            _install.Enabled = _cancel.Enabled = _browse.Enabled = true;
        }
    }

    private void StartCliply()
    {
        try { Process.Start(new ProcessStartInfo(Installer.InstalledExe(_folder.Text)) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(Installer.InstalledExe(_folder.Text)) }); }
        catch { }
    }

    // ------------------------------------------------------------------ small custom-drawn controls

    private sealed class RoundButton : Button
    {
        [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
        public bool Primary { get; set; }
        private bool _hover, _down;

        public RoundButton()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.SupportsTransparentBackColor, true);
            FlatStyle = FlatStyle.Flat;
            FlatAppearance.BorderSize = 0;
            Cursor = Cursors.Hand;
            BackColor = Color.Transparent;
        }

        protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { _hover = _down = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnMouseDown(MouseEventArgs e) { _down = true; Invalidate(); base.OnMouseDown(e); }
        protected override void OnMouseUp(MouseEventArgs e) { _down = false; Invalidate(); base.OnMouseUp(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Parent?.BackColor ?? Back);
            Color fill = Primary
                ? (Enabled ? (_down ? Color.FromArgb(106, 76, 240) : _hover ? Color.FromArgb(143, 114, 255) : Accent) : Color.FromArgb(70, 64, 110))
                : (_down ? Color.FromArgb(52, 52, 62) : _hover ? Color.FromArgb(48, 48, 58) : Surface);
            using var path = Rounded(new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f), 8);
            using var brush = new SolidBrush(fill);
            g.FillPath(brush, path);
            TextRenderer.DrawText(g, Text, Font, ClientRectangle, Enabled ? Color.White : Color.FromArgb(150, 150, 160),
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
        }
    }

    private sealed class FlatCheck : CheckBox
    {
        public FlatCheck()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer, true);
            Cursor = Cursors.Hand;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Parent?.BackColor ?? Back);
            var box = new RectangleF(1, (Height - 18) / 2f, 18, 18);
            using (var path = Rounded(box, 4))
            {
                if (Checked) { using var b = new SolidBrush(Accent); g.FillPath(b, path); }
                else { using var p = new Pen(Color.FromArgb(120, 120, 132), 1.4f); g.DrawPath(p, path); }
            }
            if (Checked)
            {
                using var pen = new Pen(Color.White, 2f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
                g.DrawLines(pen, [new PointF(box.X + 4.5f, box.Y + 9.5f), new PointF(box.X + 7.5f, box.Y + 12.5f), new PointF(box.X + 13.5f, box.Y + 5.5f)]);
            }
            TextRenderer.DrawText(g, Text, Font, new Rectangle(28, 0, Width - 28, Height), TextColor, TextFormatFlags.VerticalCenter | TextFormatFlags.Left);
        }
    }

    private sealed class ProgressLine : Control
    {
        private double _value;
        [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
        public double Value { get => _value; set { _value = Math.Clamp(value, 0, 1); Invalidate(); } }

        public ProgressLine() => SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer, true);

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.Clear(Surface);
            using var b = new SolidBrush(Accent);
            e.Graphics.FillRectangle(b, 0, 0, (float)(Width * _value), Height);
        }
    }

    private static GraphicsPath Rounded(RectangleF r, float radius)
    {
        var p = new GraphicsPath();
        float d = radius * 2;
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }
}
