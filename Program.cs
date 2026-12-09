using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace UsbOnarici;

static class Program
{
    [STAThread]
    static void Main()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        ApplicationConfiguration.Initialize();
        Application.Run(new MainForm());
    }
}

record DiskInfo(int Number, string Name, long Size, string Bus, string Letters = "")
{
    public bool IsRemovable => Bus is "USB" or "SD" or "MMC";
    public override string ToString() =>
        $"Disk {Number}: {Name}  ({Fmt.Size(Size)}, {Bus}{(IsRemovable ? "" : ", DAHİLİ")}" +
        $"{(string.IsNullOrEmpty(Letters) ? "" : ", sürücüler: " + Letters)})";
}

static class Fmt
{
    public static string Size(long b) => b >= 1L << 30 ? $"{b / (double)(1L << 30):F2} GB" :
        b >= 1L << 20 ? $"{b / (double)(1L << 20):F1} MB" : $"{b / 1024.0:F0} KB";
    public static string Mb(long mb) => Size(mb << 20);
    public static string Time(double s) => s < 0 || double.IsInfinity(s) || double.IsNaN(s) ? "?" :
        TimeSpan.FromSeconds(s).ToString(s >= 3600 ? @"h\:mm\:ss" : @"m\:ss");
}

// ---------------------------------------------------------------- Ham disk erişimi
static unsafe class Raw
{
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr sa, uint disp, uint flags, IntPtr tmpl);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool SetFilePointerEx(SafeFileHandle h, long dist, out long newPos, uint method);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool ReadFile(SafeFileHandle h, byte* buf, int n, out int done, IntPtr ov);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool WriteFile(SafeFileHandle h, byte* buf, int n, out int done, IntPtr ov);

    const uint GENERIC_READ = 0x80000000, GENERIC_WRITE = 0x40000000;
    const uint NO_BUFFERING = 0x20000000, WRITE_THROUGH = 0x80000000;

    public static SafeFileHandle Open(int disk, bool write)
    {
        var h = CreateFile($@"\\.\PhysicalDrive{disk}", GENERIC_READ | (write ? GENERIC_WRITE : 0),
            3, IntPtr.Zero, 3 /*OPEN_EXISTING*/, NO_BUFFERING | WRITE_THROUGH, IntPtr.Zero);
        if (h.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
        return h;
    }

    /// <returns>0 = başarılı, aksi halde Win32 hata kodu (-1 = eksik okuma/yazma)</returns>
    public static int Read(SafeFileHandle h, long off, byte* buf, int n)
    {
        if (!SetFilePointerEx(h, off, out _, 0)) return Marshal.GetLastWin32Error();
        if (!ReadFile(h, buf, n, out int r, IntPtr.Zero)) return Marshal.GetLastWin32Error();
        return r == n ? 0 : -1;
    }

    public static int Write(SafeFileHandle h, long off, byte* buf, int n)
    {
        if (!SetFilePointerEx(h, off, out _, 0)) return Marshal.GetLastWin32Error();
        if (!WriteFile(h, buf, n, out int r, IntPtr.Zero)) return Marshal.GetLastWin32Error();
        return r == n ? 0 : -1;
    }

    // Bu hatalar "sektör bozuk" değil, "cihaz gitti / erişim yok" demek → taramayı durdur.
    public static bool IsFatal(int err) => err is 5 or 21 or 55 or 433 or 1167;
    // Dosya düzeyinde: cihaz çıkarıldı / yanıt vermiyor
    public static bool DeviceGone(int err) => err is 21 or 55 or 433 or 1167;
}

record SrcDrive(string Root, string Text)
{
    public override string ToString() => Text;
}

// ---------------------------------------------------------------- Blok haritası
sealed class MapPanel : Panel
{
    public const byte Untested = 0, Written = 1, Ok = 2, Bad = 3;
    public byte[]? States;
    public (long Start, long Len)? Selection;

    static readonly Brush BUnt = new SolidBrush(Color.FromArgb(215, 215, 215));
    static readonly Brush BWr = new SolidBrush(Color.FromArgb(240, 190, 40));
    static readonly Brush BOk = new SolidBrush(Color.FromArgb(70, 170, 100));
    static readonly Brush BBad = new SolidBrush(Color.FromArgb(215, 45, 55));
    static readonly Brush BSel = new SolidBrush(Color.FromArgb(40, 120, 220));

    public MapPanel() { DoubleBuffered = true; BackColor = Color.White; BorderStyle = BorderStyle.FixedSingle; }

    protected override void OnResize(EventArgs e) { base.OnResize(e); Invalidate(); }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        const int cell = 7, step = 8, legendH = 22;
        int cols = Math.Max(1, (ClientSize.Width - 4) / step);
        int rows = Math.Max(1, (ClientSize.Height - legendH - 4) / step);

        // Lejant
        int lx = 4, ly = ClientSize.Height - legendH + 4;
        foreach (var (b, t) in new[] { (BUnt, "Test edilmedi"), (BWr, "Yazıldı"), (BOk, "Sağlam"), (BBad, "Bozuk"), (BSel, "Oluşturulacak bölüm") })
        {
            g.FillRectangle(b, lx, ly + 2, 10, 10);
            g.DrawString(t, Font, Brushes.Black, lx + 13, ly);
            lx += 22 + (int)g.MeasureString(t, Font).Width;
        }

        var s = States;
        if (s == null || s.Length == 0) return;
        long n = s.Length;
        long cells = Math.Min(n, (long)cols * rows);
        var sel = Selection;

        for (long c = 0; c < cells; c++)
        {
            long a = c * n / cells, z = (c + 1) * n / cells;
            bool bad = false, unt = false, wr = false;
            for (long i = a; i < z; i++)
            {
                byte v = s[i];
                if (v == Bad) { bad = true; break; }
                if (v == Untested) unt = true; else if (v == Written) wr = true;
            }
            Brush br = bad ? BBad : unt ? BUnt : wr ? BWr : BOk;
            if (!bad && sel is { } r && a >= r.Start && z <= r.Start + r.Len) br = BSel;
            g.FillRectangle(br, 2 + (int)(c % cols) * step, 2 + (int)(c / cols) * step, cell, cell);
        }
    }
}

// ---------------------------------------------------------------- Ana pencere
sealed class MainForm : Form
{
    const int BlockSize = 1 << 20; // 1 MB

    readonly ComboBox cmbDisk = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 560 };
    readonly Button btnRefresh = new() { Text = "Yenile", AutoSize = true };
    readonly RadioButton rbFull = new() { Text = "Tam test (yaz + doğrula) — önerilir, sahte kapasiteyi de yakalar", AutoSize = true, Checked = true };
    readonly RadioButton rbQuick = new() { Text = "Hızlı test (sadece okuma)", AutoSize = true };
    readonly ComboBox cmbFs = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 80 };
    readonly TextBox txtLabel = new() { Text = "USB", Width = 110, MaxLength = 11 };
    readonly NumericUpDown numMargin = new() { Minimum = 0, Maximum = 4096, Value = 16, Width = 70 };
    readonly Button btnScan = new() { Text = "1) Taramayı Başlat", AutoSize = true };
    readonly Button btnCancel = new() { Text = "İptal", AutoSize = true, Enabled = false };
    readonly Button btnPart = new() { Text = "2) Sağlam Alana Bölüm Oluştur", AutoSize = true, Enabled = false };
    readonly MapPanel map = new() { Dock = DockStyle.Fill };
    readonly ProgressBar bar = new() { Dock = DockStyle.Fill, Maximum = 1000, Height = 18 };
    readonly Label lblStatus = new() { Dock = DockStyle.Fill, AutoSize = true, Text = "Hazır." };
    readonly TextBox txtLog = new() { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Font = new Font("Consolas", 9f), BackColor = Color.White };
    readonly System.Windows.Forms.Timer uiTimer = new() { Interval = 300 };

    // Veri kurtarma sekmesi
    readonly ComboBox cmbSrc = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 480 };
    readonly Button btnSrcRefresh = new() { Text = "Yenile", AutoSize = true };
    readonly TextBox txtDst = new() { Width = 480, Text = Path.Combine(Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\", "Kurtarilan") };
    readonly Button btnDst = new() { Text = "Gözat...", AutoSize = true };
    readonly CheckBox chkPartial = new() { Text = "Kısmen okunabilen dosyaları da kaydet (okunamayan yerler sıfırla doldurulur)", AutoSize = true, Checked = true };
    readonly CheckBox chkFine = new() { Text = "Bozuk bloklarda 4 KB'lık parçalarla tekrar dene (daha çok veri kurtarır, yavaştır)", AutoSize = true, Checked = true };
    readonly CheckBox chkSkip = new() { Text = "Hedefte zaten sağlam kopyalanmış dosyaları atla (yarıda kalan işe devam eder)", AutoSize = true, Checked = true };
    readonly Button btnRecover = new() { Text = "Kurtarmayı Başlat", AutoSize = true };
    readonly Button btnRecCancel = new() { Text = "İptal", AutoSize = true, Enabled = false };

    CancellationTokenSource? cts;
    DiskInfo? disk;
    byte[]? states;
    (long Start, long Len)? best;

    // İlerleme (iş parçacığından yazılır, zamanlayıcıyla okunur)
    string phase = "";
    long done, total, badCount;
    DateTime phaseStart;
    bool recovering;
    long recFiles, recFileIdx, recDamaged, recFailed;
    string recCurrent = "";

    public MainForm()
    {
        Text = "USB Onarıcı — bozuk alanları ayır, sağlam alana bölüm aç, veri kurtar";
        Size = new Size(920, 760);
        MinimumSize = new Size(720, 560);
        StartPosition = FormStartPosition.CenterScreen;
        Font = new Font("Segoe UI", 9f);

        cmbFs.Items.AddRange(new object[] { "exFAT", "NTFS", "FAT32" });
        cmbFs.SelectedIndex = 0;

        FlowLayoutPanel Row(params Control[] cs)
        {
            var f = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, WrapContents = true, Margin = new Padding(0, 2, 0, 2) };
            foreach (var c in cs) { c.Margin = new Padding(3, 4, 3, 3); f.Controls.Add(c); }
            return f;
        }
        Label L(string t) => new() { Text = t, AutoSize = true, Padding = new Padding(0, 4, 0, 0) };
        TableLayoutPanel Table(int autoRows, bool fillLast)
        {
            var t = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, Padding = new Padding(6) };
            for (int i = 0; i < autoRows; i++) t.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            t.RowStyles.Add(fillLast ? new RowStyle(SizeType.Percent, 100) : new RowStyle(SizeType.AutoSize));
            return t;
        }

        // Sekme 1: tara + bölüm aç
        var t1 = Table(4, true);
        t1.Controls.Add(Row(L("Disk:"), cmbDisk, btnRefresh));
        t1.Controls.Add(Row(rbFull, rbQuick));
        t1.Controls.Add(Row(L("Dosya sistemi:"), cmbFs, L("Etiket:"), txtLabel, L("Bozuk alan çevresinde güvenlik payı (MB):"), numMargin));
        t1.Controls.Add(Row(btnScan, btnCancel, btnPart));
        t1.Controls.Add(map);

        // Sekme 2: veri kurtar
        var t2 = Table(7, true);
        t2.Controls.Add(Row(L("Kaynak (bozuk) sürücü:"), cmbSrc, btnSrcRefresh));
        t2.Controls.Add(Row(L("Hedef klasör:"), txtDst, btnDst));
        t2.Controls.Add(Row(chkPartial));
        t2.Controls.Add(Row(chkFine));
        t2.Controls.Add(Row(chkSkip));
        t2.Controls.Add(Row(btnRecover, btnRecCancel));
        t2.Controls.Add(new Label
        {
            AutoSize = true, MaximumSize = new Size(860, 0), ForeColor = Color.DimGray, Margin = new Padding(6, 8, 6, 0),
            Text = "Kaynak diske hiçbir şey yazılmaz, format atılmaz. Dosyalar tek tek okunur. Okunamayan parçalar atlanır " +
                   "ve hedefteki \"_KURTARMA_RAPORU.txt\" dosyasında listelenir. Hedef, BAŞKA bir diskte olmalıdır " +
                   "(ör. bilgisayarın kendi diski ya da başka bir bölüm). Kurtarma bittikten sonra \"Tara ve Bölüm Aç\" " +
                   "sekmesiyle USB'yi onarıp dosyaları geri kopyalayabilirsiniz."
        });
        t2.Controls.Add(new Panel());

        var tabs = new TabControl { Dock = DockStyle.Fill };
        var p1 = new TabPage("Tara ve Bölüm Aç"); p1.Controls.Add(t1);
        var p2 = new TabPage("Veri Kurtar (format atmadan)"); p2.Controls.Add(t2);
        tabs.TabPages.Add(p1); tabs.TabPages.Add(p2);

        var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, Padding = new Padding(8) };
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 60));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 40));
        root.Controls.Add(tabs);
        root.Controls.Add(bar);
        root.Controls.Add(lblStatus);
        root.Controls.Add(txtLog);
        Controls.Add(root);

        btnRefresh.Click += (_, _) => LoadDisks();
        btnScan.Click += async (_, _) => await ScanAsync();
        btnCancel.Click += (_, _) => { cts?.Cancel(); Log("İptal isteniyor (mevcut blok bitince durur)..."); };
        btnPart.Click += async (_, _) => await PartitionAsync();
        numMargin.ValueChanged += (_, _) => { if (states != null && !Busy) Analyze(); };
        btnSrcRefresh.Click += (_, _) => LoadSources();
        btnDst.Click += (_, _) =>
        {
            using var dlg = new FolderBrowserDialog { Description = "Kurtarılan dosyaların kaydedileceği klasör (başka bir diskte)", UseDescriptionForTitle = true };
            if (dlg.ShowDialog(this) == DialogResult.OK) txtDst.Text = dlg.SelectedPath;
        };
        btnRecover.Click += async (_, _) => await RecoverAsync();
        btnRecCancel.Click += (_, _) => { cts?.Cancel(); Log("İptal isteniyor (mevcut parça bitince durur)..."); };
        uiTimer.Tick += (_, _) => UpdateProgress();
        Shown += (_, _) => { LoadDisks(); LoadSources(); };
        FormClosing += (s, e) =>
        {
            if (Busy && MessageBox.Show("İşlem sürüyor. Yine de kapatılsın mı?", Text, MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes)
                e.Cancel = true;
        };

        Log("Not: Tam test ve bölüm oluşturma diskteki TÜM verileri siler. Önce yedek alın.");
    }

    bool Busy => !btnScan.Enabled;

    void Log(string s)
    {
        if (InvokeRequired) { BeginInvoke(() => Log(s)); return; }
        txtLog.AppendText($"[{DateTime.Now:HH:mm:ss}] {s}{Environment.NewLine}");
    }

    void SetBusy(bool b)
    {
        btnScan.Enabled = btnRefresh.Enabled = cmbDisk.Enabled = rbFull.Enabled = rbQuick.Enabled = !b;
        btnRecover.Enabled = cmbSrc.Enabled = btnSrcRefresh.Enabled = btnDst.Enabled = txtDst.Enabled = !b;
        btnCancel.Enabled = btnRecCancel.Enabled = b;
        btnPart.Enabled = !b && best != null;
        if (b) uiTimer.Start(); else { uiTimer.Stop(); UpdateProgress(); }
    }

    // ------------------------------------------------------------ Disk listesi
    static List<DiskInfo> QueryDisks()
    {
        // USB/SD ve dahili diskler. Windows'un önyüklendiği disk, sistem (EFI) diski, Windows sürücüsünü (C:)
        // ya da sayfa dosyasını barındıran diskler ve Depolama Alanları sanal diskleri ASLA listelenmez.
        const string ps = @"
$skip = @($env:SystemDrive.Substring(0,1).ToUpper())
$skip += @(Get-CimInstance Win32_PageFileUsage -ErrorAction SilentlyContinue | ForEach-Object { $_.Name.Substring(0,1).ToUpper() })
$d = @(Get-Disk | Where-Object { -not $_.IsBoot -and -not $_.IsSystem -and [string]$_.BusType -ne 'Spaces' } | ForEach-Object {
    $disk = $_
    $L = @(Get-Partition -DiskNumber $disk.Number -ErrorAction SilentlyContinue |
           Where-Object { [string]$_.DriveLetter -match '^[A-Za-z]$' } | ForEach-Object { ([string]$_.DriveLetter).ToUpper() })
    if (@($L | Where-Object { $skip -contains $_ }).Count -eq 0) {
        [pscustomobject]@{ Number = $disk.Number; Name = [string]$disk.FriendlyName; Size = [long]$disk.Size;
                           Bus = [string]$disk.BusType; Letters = ($L -join ', ') }
    }
})
ConvertTo-Json -InputObject $d -Compress";
        string json = RunPs(ps);
        if (string.IsNullOrWhiteSpace(json)) return new();
        return JsonSerializer.Deserialize<List<DiskInfo>>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? new();
    }

    static string RunPs(string script)
    {
        var psi = new ProcessStartInfo("powershell.exe",
            "-NoProfile -NonInteractive -EncodedCommand " + Convert.ToBase64String(Encoding.Unicode.GetBytes(script)))
        { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true, StandardOutputEncoding = Encoding.UTF8 };
        using var p = Process.Start(psi)!;
        string o = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        return o.Trim();
    }

    /// <summary>Sürücü harfinin bulunduğu fiziksel disk numarası (bilinmiyorsa null).</summary>
    static int? DiskNumberOf(char letter)
    {
        if (!char.IsLetter(letter)) return null;
        string o = RunPs($"(Get-Partition -DriveLetter {letter} -ErrorAction SilentlyContinue).DiskNumber");
        return int.TryParse(o, out int n) ? n : null;
    }

    /// <summary>Dahili disklerde ikinci, yazarak onay: yanlış diski silmeye karşı.</summary>
    bool ConfirmInternal(DiskInfo d)
    {
        if (d.IsRemovable) return true;
        using var f = new Form
        {
            Text = "Dahili disk — son onay", FormBorderStyle = FormBorderStyle.FixedDialog, StartPosition = FormStartPosition.CenterParent,
            MinimizeBox = false, MaximizeBox = false, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Padding = new Padding(12), Font = Font
        };
        var lbl = new Label
        {
            AutoSize = true, MaximumSize = new Size(480, 0), ForeColor = Color.DarkRed,
            Text = $"{d}\n\nBu bir DAHİLİ disk" +
                   (string.IsNullOrEmpty(d.Letters) ? "." : $" ve üzerinde {d.Letters} sürücüleri var. Bu sürücülerdeki her şey silinecek.") +
                   $"\n\nOnaylamak için disk numarasını ({d.Number}) yazın:"
        };
        var txt = new TextBox { Width = 80 };
        var ok = new Button { Text = "Sil ve devam et", AutoSize = true, DialogResult = DialogResult.OK, Enabled = false };
        var cancel = new Button { Text = "Vazgeç", AutoSize = true, DialogResult = DialogResult.Cancel };
        txt.TextChanged += (_, _) => ok.Enabled = txt.Text.Trim() == d.Number.ToString();
        var flow = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false };
        var buttons = new FlowLayoutPanel { AutoSize = true };
        buttons.Controls.Add(ok); buttons.Controls.Add(cancel);
        flow.Controls.Add(lbl); flow.Controls.Add(txt); flow.Controls.Add(buttons);
        f.Controls.Add(flow);
        f.AcceptButton = ok; f.CancelButton = cancel;
        return f.ShowDialog(this) == DialogResult.OK;
    }

    async void LoadDisks()
    {
        cmbDisk.Items.Clear();
        Log("Diskler aranıyor (Windows'un kurulu olduğu disk gösterilmez)...");
        try
        {
            var list = await Task.Run(QueryDisks);
            foreach (var d in list) cmbDisk.Items.Add(d);
            if (list.Count > 0) cmbDisk.SelectedIndex = 0;
            Log(list.Count == 0 ? "Uygun disk bulunamadı. USB'yi takıp 'Yenile'ye basın." : $"{list.Count} disk bulundu.");
        }
        catch (Exception ex) { Log("Disk listesi alınamadı: " + ex.Message); }
    }

    // ------------------------------------------------------------ diskpart
    static (int Code, string Output) RunDiskpart(string script)
    {
        string f = Path.Combine(Path.GetTempPath(), $"usbonarici_{Guid.NewGuid():N}.txt");
        File.WriteAllText(f, script, Encoding.ASCII);
        try
        {
            var psi = new ProcessStartInfo("diskpart.exe", $"/s \"{f}\"")
            {
                RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true,
                StandardOutputEncoding = Encoding.GetEncoding(CultureInfo.CurrentCulture.TextInfo.OEMCodePage)
            };
            using var p = Process.Start(psi)!;
            string o = p.StandardOutput.ReadToEnd();
            p.WaitForExit();
            return (p.ExitCode, o);
        }
        finally { try { File.Delete(f); } catch { } }
    }

    // ------------------------------------------------------------ Tarama
    async Task ScanAsync()
    {
        if (cmbDisk.SelectedItem is not DiskInfo d) { Log("Önce bir disk seçin."); return; }
        bool full = rbFull.Checked;
        if (full && MessageBox.Show($"{d}\n\nTam test bu diskteki TÜM VERİLERİ SİLECEK.\nDevam edilsin mi?",
                Text, MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
            return;
        if (full && !ConfirmInternal(d)) return;

        recovering = false;
        disk = d;
        best = null;
        states = new byte[d.Size / BlockSize];
        map.States = states;
        map.Selection = null;
        map.Invalidate();
        badCount = 0;
        cts = new CancellationTokenSource();
        SetBusy(true);
        Log($"Tarama başladı: {d} — {(full ? "tam test" : "hızlı test")}, {states.Length} blok × 1 MB");
        var sw = Stopwatch.StartNew();
        try
        {
            var st = states; var tok = cts.Token;
            await Task.Run(() => RunScan(d, full, st, tok));
            Log($"Tarama bitti ({Fmt.Time(sw.Elapsed.TotalSeconds)}).");
            Analyze();
        }
        catch (OperationCanceledException) { Log("Tarama iptal edildi."); }
        catch (Exception ex) { Log("HATA: " + ex.Message); }
        finally { phase = "Bitti"; SetBusy(false); }
    }

    unsafe void RunScan(DiskInfo d, bool full, byte[] st, CancellationToken ct)
    {
        long n = st.Length;
        if (full)
        {
            Log("Disk temizleniyor (diskpart clean) ki ham yazma yapılabilsin...");
            var (code, outp) = RunDiskpart($"select disk {d.Number}\nattributes disk clear readonly noerr\nclean\n");
            if (code != 0) Log("Uyarı: diskpart clean başarısız oldu:\n" + outp.Trim());
        }

        using var h = Raw.Open(d.Number, full);
        byte* buf = (byte*)NativeMemory.AlignedAlloc(BlockSize, 4096);
        byte* exp = (byte*)NativeMemory.AlignedAlloc(BlockSize, 4096);
        try
        {
            if (full)
            {
                // Geçiş 1: her bloğa kendine özgü desen yaz. Bütün disk yazıldıktan sonra okumak,
                // sahte kapasiteli (adresleri başa saran) USB'leri de yakalar.
                StartPhase("Yazılıyor", n);
                for (long i = 0; i < n; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    Fill(buf, i);
                    int e = Raw.Write(h, i * BlockSize, buf, BlockSize);
                    if (e != 0 && Raw.IsFatal(e)) throw new IOException($"Yazma durdu (hata {e}): cihaz çıkarıldı ya da kilitli.");
                    if (e != 0) { e = Raw.Write(h, i * BlockSize, buf, BlockSize); }
                    if (e != 0) { st[i] = MapPanel.Bad; badCount++; } else st[i] = MapPanel.Written;
                    done = i + 1;
                }
            }

            // Geçiş 2: oku (ve tam testte doğrula)
            StartPhase(full ? "Doğrulanıyor" : "Okunuyor", n);
            for (long i = 0; i < n; i++)
            {
                ct.ThrowIfCancellationRequested();
                done = i + 1;
                if (st[i] == MapPanel.Bad) continue;
                int e = Raw.Read(h, i * BlockSize, buf, BlockSize);
                if (e != 0 && Raw.IsFatal(e)) throw new IOException($"Okuma durdu (hata {e}): cihaz çıkarıldı.");
                if (e != 0) e = Raw.Read(h, i * BlockSize, buf, BlockSize);
                bool ok = e == 0;
                if (ok && full)
                {
                    Fill(exp, i);
                    ok = new ReadOnlySpan<byte>(buf, BlockSize).SequenceEqual(new ReadOnlySpan<byte>(exp, BlockSize));
                }
                if (ok) st[i] = MapPanel.Ok; else { st[i] = MapPanel.Bad; badCount++; }
            }
        }
        finally
        {
            NativeMemory.AlignedFree(buf);
            NativeMemory.AlignedFree(exp);
        }
    }

    void StartPhase(string name, long n) { phase = name; total = n; done = 0; phaseStart = DateTime.Now; }

    static unsafe void Fill(byte* p, long idx)
    {
        ulong* q = (ulong*)p;
        ulong x = ((ulong)idx + 1) * 0x9E3779B97F4A7C15UL ^ 0xD1B54A32D192ED03UL;
        for (int k = 0; k < BlockSize / 8; k++)
        {
            x ^= x << 13; x ^= x >> 7; x ^= x << 17;
            q[k] = x ^ (ulong)idx;
        }
    }

    void UpdateProgress()
    {
        long d = done, t = total;
        bar.Value = t > 0 ? (int)Math.Min(1000, d * 1000 / t) : 0;
        double sec = (DateTime.Now - phaseStart).TotalSeconds;
        double speed = sec > 0.5 ? d / sec : 0;
        double eta = speed > 0 ? (t - d) / speed : double.NaN;
        if (recovering)
        {
            double mbps = speed / (1 << 20);
            lblStatus.Text = t == 0 ? (phase.Length > 0 ? $"{phase}... {recFiles} dosya bulundu" : "Hazır.") :
                $"{phase}: {Fmt.Size(d)} / {Fmt.Size(t)}  •  {mbps:F1} MB/s  •  kalan ~{Fmt.Time(eta)}  •  dosya {recFileIdx}/{recFiles}" +
                $"  •  hasarlı: {recDamaged}, kurtarılamayan: {recFailed}\n{recCurrent}";
            return;
        }
        lblStatus.Text = t == 0 ? "Hazır." :
            $"{phase}: {Fmt.Mb(d)} / {Fmt.Mb(t)}   •   {speed:F1} MB/s   •   kalan ~{Fmt.Time(eta)}   •   bozuk: {Fmt.Mb(badCount)}";
        map.Invalidate();
    }

    // ------------------------------------------------------------ Sonuç analizi
    void Analyze()
    {
        var st = states!;
        long n = st.Length, margin = (long)numMargin.Value;
        best = null;

        // Bozuk bölgeleri listele
        var regions = new List<(long s, long e)>();
        for (long i = 0; i < n; i++)
        {
            if (st[i] != MapPanel.Bad) continue;
            long s = i;
            while (i + 1 < n && st[i + 1] == MapPanel.Bad) i++;
            regions.Add((s, i + 1));
        }
        long bad = regions.Sum(r => r.e - r.s);
        Log($"Sonuç: {Fmt.Mb(n - bad)} sağlam, {Fmt.Mb(bad)} bozuk, {regions.Count} bozuk bölge.");
        foreach (var r in regions.Take(15)) Log($"   bozuk: {r.s} MB – {r.e} MB  ({Fmt.Mb(r.e - r.s)})");
        if (regions.Count > 15) Log($"   ... ve {regions.Count - 15} bölge daha");

        if (n == 0 || st[0] == MapPanel.Bad)
        {
            Log("İlk 1 MB bozuk: bölüm tablosu yazılamıyor, bu disk bu yöntemle kullanılamaz.");
            map.Selection = null; map.Invalidate(); btnPart.Enabled = false;
            return;
        }

        // En büyük kesintisiz sağlam aralık (bozuk alanların çevresinde güvenlik payı bırakılarak)
        for (long i = 0; i < n; i++)
        {
            if (st[i] != MapPanel.Ok) continue;
            long s = i;
            while (i + 1 < n && st[i + 1] == MapPanel.Ok) i++;
            long e = i + 1;
            if (s > 0) s += margin;      // öncesinde bozuk alan var
            if (e < n) e -= margin;      // sonrasında bozuk alan var
            if (s < 1) s = 1;            // ilk 1 MB bölüm tablosu için ayrılır
            if (e - s > (best?.Len ?? 0)) best = (s, e - s);
        }

        if (best is not { } b || b.Len < 8)
        {
            best = null;
            Log("Bölüm açılacak kadar büyük (en az 8 MB) sağlam alan bulunamadı.");
        }
        else
        {
            Log($"En büyük sağlam alan: {b.Start} MB'tan itibaren {Fmt.Mb(b.Len)} (diskin %{b.Len * 100.0 / n:F1}'i). " +
                "'Bölüm Oluştur' ile bu alana bölüm açabilirsiniz.");
        }
        map.Selection = best;
        map.Invalidate();
        btnPart.Enabled = best != null;
    }

    // ------------------------------------------------------------ Bölüm oluşturma
    async Task PartitionAsync()
    {
        if (disk is not { } d || best is not { } b) return;
        string fs = (string)cmbFs.SelectedItem!;
        if (fs == "FAT32" && b.Len > 32768)
        {
            Log("FAT32, diskpart ile 32 GB üstünde biçimlendirilemiyor; exFAT kullanılacak.");
            fs = "exFAT";
        }
        string label = new string(txtLabel.Text.Where(c => char.IsLetterOrDigit(c) || c is ' ' or '_' or '-').ToArray()).Trim();
        if (label.Length == 0) label = "USB";

        if (MessageBox.Show($"{d}\n\nDisk silinip {b.Start} MB konumundan başlayan {Fmt.Mb(b.Len)} boyutunda\n{fs} bölümü oluşturulacak. TÜM VERİLER SİLİNECEK.\n\nDevam edilsin mi?",
                Text, MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
            return;
        if (!ConfirmInternal(d)) return;

        SetBusy(true);
        btnCancel.Enabled = btnRecCancel.Enabled = false;
        recovering = false;
        phase = "Bölüm oluşturuluyor"; total = 0;
        lblStatus.Text = "Bölüm oluşturuluyor ve biçimlendiriliyor...";
        try
        {
            // Disk numarası bu arada başka bir diske geçmiş olmasın
            var now = await Task.Run(QueryDisks);
            if (!now.Any(x => x.Number == d.Number && x.Name == d.Name && x.Size == d.Size))
            {
                Log("Disk değişmiş ya da çıkarılmış görünüyor. Güvenlik için işlem durduruldu; yeniden tarayın.");
                return;
            }

            string table = d.Size >= (2L << 40) ? "gpt" : "mbr";
            string script =
                $"select disk {d.Number}\n" +
                "attributes disk clear readonly noerr\n" +
                "clean\n" +
                $"convert {table}\n" +
                $"create partition primary offset={b.Start * 1024} size={b.Len}\n" +
                $"format fs={fs} label=\"{label}\" quick\n" +
                "assign\n";
            Log("diskpart çalıştırılıyor:\n" + script.Trim());
            var (code, outp) = await Task.Run(() => RunDiskpart(script));
            Log(outp.Trim());
            if (code == 0)
            {
                Log($"TAMAM: Bozuk alanlar bölüm dışında bırakıldı. Kullanılabilir alan: {Fmt.Mb(b.Len)}.");
                MessageBox.Show("Bölüm oluşturuldu ve biçimlendirildi.", Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            else Log($"diskpart hata kodu {code} döndürdü. Yukarıdaki çıktıya bakın.");
        }
        catch (Exception ex) { Log("HATA: " + ex.Message); }
        finally { SetBusy(false); }
    }

    // ------------------------------------------------------------ Veri kurtarma (format atmadan)
    async void LoadSources()
    {
        cmbSrc.Items.Clear();
        try
        {
            var list = await Task.Run(() =>
            {
                string sys = Path.GetPathRoot(Environment.SystemDirectory) ?? "";
                var r = new List<SrcDrive>();
                foreach (var di in DriveInfo.GetDrives())
                {
                    if (string.Equals(di.Name, sys, StringComparison.OrdinalIgnoreCase)) continue;
                    if (di.DriveType is DriveType.Network or DriveType.NoRootDirectory or DriveType.Ram) continue;
                    string kind = di.DriveType switch { DriveType.Removable => "çıkarılabilir", DriveType.CDRom => "CD/DVD", _ => "disk" };
                    string t;
                    try
                    {
                        t = di.IsReady
                            ? $"{di.Name}  {di.VolumeLabel}  ({di.DriveFormat}, {Fmt.Size(di.TotalSize)}, {kind})"
                            : $"{di.Name}  (hazır değil / dosya sistemi okunamıyor)";
                    }
                    catch { t = $"{di.Name}  (okunamıyor)"; }
                    r.Add(new SrcDrive(di.Name, t));
                }
                return r;
            });
            foreach (var s in list) cmbSrc.Items.Add(s);
            if (list.Count > 0) cmbSrc.SelectedIndex = 0;
        }
        catch (Exception ex) { Log("Sürücü listesi alınamadı: " + ex.Message); }
    }

    async Task RecoverAsync()
    {
        if (cmbSrc.SelectedItem is not SrcDrive src) { Log("Önce kaynak sürücüyü seçin."); return; }
        if (!Directory.Exists(src.Root))
        {
            Log($"{src.Root} açılamıyor. Dosya sistemi tamamen bozuksa (RAW) dosya düzeyinde kurtarma yapılamaz.");
            return;
        }
        string dst;
        try { dst = Path.GetFullPath(txtDst.Text.Trim()); }
        catch { Log("Hedef klasör geçersiz."); return; }
        if (dst.StartsWith(src.Root, StringComparison.OrdinalIgnoreCase)) { Log("Hedef klasör, kaynak sürücünün içinde olamaz."); return; }

        bool partial = chkPartial.Checked, fine = chkFine.Checked, skip = chkSkip.Checked;
        cts = new CancellationTokenSource();
        recovering = true;
        phase = "Hazırlanıyor"; total = done = 0;
        recFiles = recFileIdx = recDamaged = recFailed = 0; recCurrent = "";
        SetBusy(true);
        var sw = Stopwatch.StartNew();
        try
        {
            var (a, b) = await Task.Run(() => (DiskNumberOf(src.Root[0]), DiskNumberOf(dst[0])));
            if (a != null && a == b && MessageBox.Show(
                    "Hedef klasör, bozuk sürücüyle AYNI fiziksel diskte.\nBozuk diske yazmak verileri daha da bozabilir. " +
                    "Hedefi başka bir diskte seçmeniz önerilir.\n\nYine de devam edilsin mi?",
                    Text, MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
                return;

            string outDir = Path.Combine(dst, "Kurtarilan_" + src.Root[0]);
            Directory.CreateDirectory(outDir);
            Log($"Kurtarma başladı: {src.Root} → {outDir}");
            var tok = cts.Token;
            await Task.Run(() => RunRecover(src.Root, outDir, partial, fine, skip, tok));
            Log($"Kurtarma bitti ({Fmt.Time(sw.Elapsed.TotalSeconds)}). Rapor: {Path.Combine(outDir, "_KURTARMA_RAPORU.txt")}");
        }
        catch (OperationCanceledException) { Log("Kurtarma iptal edildi. Tekrar başlatırsanız kopyalanmış dosyalar atlanır."); }
        catch (Exception ex) { Log("HATA: " + ex.Message); }
        finally { phase = ""; total = 0; SetBusy(false); }
    }

    void RunRecover(string srcRoot, string outDir, bool partial, bool fine, bool skip, CancellationToken ct)
    {
        // Önceki çalıştırmada hasarlı kaydedilen dosyalar: devam modunda tekrar denenir
        string listPath = Path.Combine(outDir, "_hasarli_dosyalar.txt");
        var prevDamaged = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try { if (File.Exists(listPath)) foreach (var l in File.ReadAllLines(listPath)) if (l.Length > 0) prevDamaged.Add(l); } catch { }

        // 1) Dosyaları listele (okunamayan klasörler atlanır)
        phase = "Dosyalar listeleniyor"; phaseStart = DateTime.Now;
        var files = new List<(string Path, long Size)>();
        var badDirs = new List<string>();
        var stack = new Stack<string>();
        stack.Push(srcRoot);
        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            string dir = stack.Pop();
            try
            {
                foreach (var e in new DirectoryInfo(dir).EnumerateFileSystemInfos())
                {
                    if (dir == srcRoot && (e.Name.Equals("System Volume Information", StringComparison.OrdinalIgnoreCase) ||
                                           e.Name.Equals("$RECYCLE.BIN", StringComparison.OrdinalIgnoreCase))) continue;
                    if (e is DirectoryInfo d) { if (!d.Attributes.HasFlag(FileAttributes.ReparsePoint)) stack.Push(d.FullName); }
                    else if (e is FileInfo f) { files.Add((f.FullName, f.Length)); recFiles = files.Count; }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (Raw.DeviceGone(ex.HResult & 0xFFFF)) throw new IOException("Cihaz bağlantısı koptu.");
                badDirs.Add(dir);
                Log($"Klasör okunamadı (atlandı): {dir} — {ex.Message}");
            }
        }

        long need = files.Sum(f => f.Size);
        Log($"{files.Count} dosya bulundu, toplam {Fmt.Size(need)}.");
        try
        {
            long free = new DriveInfo(Path.GetPathRoot(outDir)!).AvailableFreeSpace;
            if (free < need && Invoke(() => MessageBox.Show(this,
                    $"Hedefteki boş alan ({Fmt.Size(free)}) yetmeyebilir (gereken en fazla {Fmt.Size(need)}).\nYine de devam edilsin mi?",
                    Text, MessageBoxButtons.YesNo, MessageBoxIcon.Warning)) != DialogResult.Yes)
                throw new OperationCanceledException();
        }
        catch (ArgumentException) { } // ağ yolu vb.

        // 2) Kopyala
        phase = "Kopyalanıyor"; total = need; done = 0; phaseStart = DateTime.Now;
        var damaged = new List<(string Rel, long Lost, long Size)>();
        var failed = new List<(string Rel, string Why)>();
        var processed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long skipped = 0, copied = 0;
        byte[] buf = new byte[1 << 20];
        try
        {
            foreach (var (path, size) in files)
            {
                ct.ThrowIfCancellationRequested();
                recFileIdx++;
                string rel = Path.GetRelativePath(srcRoot, path);
                recCurrent = rel;
                string dst = Path.Combine(outDir, rel);
                long before = done;

                if (skip && !prevDamaged.Contains(rel) && File.Exists(dst) && new FileInfo(dst).Length == size)
                {
                    done = before + size; skipped++; processed.Add(rel);
                    continue;
                }
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
                    long lost = CopyOne(path, dst, size, partial, fine, buf, ct);
                    if (lost == 0) copied++;
                    else
                    {
                        damaged.Add((rel, lost, size)); recDamaged++;
                        Log(partial ? $"Hasarlı kaydedildi: {rel} ({Fmt.Size(lost)} okunamadı)"
                                    : $"Atlandı (okunamayan alan var): {rel}");
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    if (ex is IOException && Raw.DeviceGone(ex.HResult & 0xFFFF))
                        throw new IOException("Cihaz bağlantısı koptu. Tekrar takıp başlatırsanız kalan dosyalardan devam edilir.");
                    failed.Add((rel, ex.Message)); recFailed++;
                    Log($"Kurtarılamadı: {rel} — {ex.Message}");
                }
                done = before + size;
                processed.Add(rel);
            }
        }
        finally
        {
            var still = damaged.Select(x => x.Rel)
                .Concat(prevDamaged.Where(p => !processed.Contains(p)))
                .Distinct(StringComparer.OrdinalIgnoreCase);
            try { File.WriteAllLines(listPath, still); } catch { }

            var sb = new StringBuilder();
            sb.AppendLine(new string('=', 70));
            sb.AppendLine($"USB Onarıcı — Kurtarma raporu   {DateTime.Now:dd.MM.yyyy HH:mm}");
            sb.AppendLine($"Kaynak: {srcRoot}    Hedef: {outDir}");
            sb.AppendLine($"Toplam dosya: {files.Count}   İşlenen: {processed.Count}   Sağlam kopyalanan: {copied}   " +
                          $"Önceden kopyalanmış (atlandı): {skipped}   Hasarlı: {damaged.Count}   Kurtarılamayan: {failed.Count}");
            if (damaged.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine(partial ? "HASARLI DOSYALAR (okunamayan kısımlar sıfırla dolduruldu, dosya açılmayabilir):"
                                      : "OKUNAMAYAN ALANI OLAN DOSYALAR (kaydedilmedi):");
                foreach (var x in damaged) sb.AppendLine($"  {x.Rel}   — {Fmt.Size(x.Lost)} / {Fmt.Size(x.Size)} okunamadı");
            }
            if (failed.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("KURTARILAMAYAN DOSYALAR:");
                foreach (var x in failed) sb.AppendLine($"  {x.Rel}   — {x.Why}");
            }
            if (badDirs.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("OKUNAMAYAN KLASÖRLER (içindekiler listelenemedi):");
                foreach (var d in badDirs) sb.AppendLine("  " + d);
            }
            try { File.AppendAllText(Path.Combine(outDir, "_KURTARMA_RAPORU.txt"), sb.ToString(), Encoding.UTF8); } catch { }
            Log($"Özet: {copied} sağlam, {skipped} atlandı (zaten vardı), {damaged.Count} hasarlı, {failed.Count} kurtarılamadı, {badDirs.Count} okunamayan klasör.");
        }
    }

    /// <summary>Dosyayı parça parça kopyalar. Okunamayan bayt sayısını döndürür (0 = tamamen sağlam).</summary>
    static long CopyOne(string src, string dst, long size, bool partial, bool fine, byte[] buf, CancellationToken ct)
    {
        const int Sector = 4096;
        long lost = 0;
        string tmp = dst + ".kurtariliyor";
        try
        {
            using (var h = File.OpenHandle(src, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var o = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16))
            {
                for (long off = 0; off < size;)
                {
                    ct.ThrowIfCancellationRequested();
                    int want = (int)Math.Min(buf.Length, size - off);
                    var span = buf.AsSpan(0, want);
                    int got = ReadSome(h, span, off, out int err);
                    if (Raw.DeviceGone(err)) throw new IOException("Cihaz bağlantısı koptu.", err);
                    if (got < want)
                    {
                        int pos = got;
                        if (fine && err != 0)
                        {
                            // Bozuk 1 MB'lık parçayı 4 KB'lık sektörlerle tek tek oku, okunabilenleri kurtar
                            while (pos < want)
                            {
                                ct.ThrowIfCancellationRequested();
                                int n = Math.Min(Sector - (int)((off + pos) % Sector), want - pos);
                                int g = ReadSome(h, span.Slice(pos, n), off + pos, out int e2);
                                if (Raw.DeviceGone(e2)) throw new IOException("Cihaz bağlantısı koptu.", e2);
                                if (g < n) { span.Slice(pos + g, n - g).Clear(); lost += n - g; }
                                pos += n;
                            }
                        }
                        else { span[pos..].Clear(); lost += want - pos; }
                    }
                    if (!partial && lost > 0) break; // zaten kaydedilmeyecek, boşuna okuma
                    o.Write(span);
                    off += want;
                }
            }
            if (lost > 0 && !partial) { File.Delete(tmp); return lost; }
            File.Move(tmp, dst, true);
            try
            {
                var fi = new FileInfo(src);
                File.SetCreationTimeUtc(dst, fi.CreationTimeUtc);
                File.SetLastWriteTimeUtc(dst, fi.LastWriteTimeUtc);
            }
            catch { }
            return lost;
        }
        catch
        {
            try { File.Delete(tmp); } catch { }
            throw;
        }
    }

    static int ReadSome(SafeFileHandle h, Span<byte> buf, long off, out int err)
    {
        int t = 0; err = 0;
        try
        {
            while (t < buf.Length)
            {
                int n = RandomAccess.Read(h, buf[t..], off + t);
                if (n == 0) break;
                t += n;
            }
        }
        catch (IOException ex) { err = ex.HResult & 0xFFFF; if (err == 0) err = -1; }
        return t;
    }
}
