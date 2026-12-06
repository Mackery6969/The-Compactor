using System.Diagnostics;
using System.Media;
using System.Runtime.InteropServices;
using Compactor.Core;

namespace Compactor.App;

sealed record Choice<T>(string Text, T Value)
{
    public override string ToString() => Text;
}

enum ItemState { Waiting, Working, Done, Skipped, Failed }

sealed class QueueItem(string path, string? relativeDir)
{
    public string Path { get; } = path;
    public string? RelativeDir { get; } = relativeDir;
    public string Name => System.IO.Path.GetFileName(Path);
    public MediaInfo? Info { get; set; }
    public ItemState State { get; set; }
    public double Fraction { get; set; }
    public string? OutputPath { get; set; }
    public string Message { get; set; } = "";
    public ListViewItem Row { get; } = new();
}

sealed class MainForm : Form
{
    const int ColFile = 0, ColLength = 1, ColSize = 2, ColEstimate = 3, ColStatus = 4;
    static readonly double[] Presets = [8, 10, 25, 50, 100, 500];

    readonly AppSettings settings = AppSettings.Load();
    readonly Compressor? compressor = Compressor.TryCreate();
    readonly List<QueueItem> items = [];
    readonly SemaphoreSlim probeGate = new(4);
    readonly TaskbarProgress taskbar = new();
    readonly Stopwatch runClock = new();
    readonly string[] startupPaths;
    CancellationTokenSource? cts;
    bool running, syncing;
    int finishedThisRun;

    // Controls
    readonly ToolTip tips = new() { AutoPopDelay = 15000, InitialDelay = 400 };
    readonly DropZone drop = new();
    TableLayoutPanel root = null!, settingsGrid = null!;
    readonly FlowLayoutPanel presetPanel = new() { AutoSize = true, WrapContents = false, Margin = new Padding(0) };
    readonly NumericUpDown sizeBox = new() { DecimalPlaces = 1, Minimum = 0.1M, Maximum = 100000M, Width = 76, TextAlign = HorizontalAlignment.Right };
    readonly CheckBox flexCheck = new() { Text = "If that would hurt quality, allow up to", AutoSize = true };
    readonly NumericUpDown maxBox = new() { DecimalPlaces = 0, Minimum = 1M, Maximum = 100000M, Width = 76, TextAlign = HorizontalAlignment.Right };
    readonly ComboBox floorBox = Combo(190), codecBox = Combo(290), speedBox = Combo(160);
    readonly ComboBox resBox = Combo(90), fpsBox = Combo(160), audioBox = Combo(120);
    readonly CheckBox gpuCheck = new() { Text = "Use NVIDIA GPU", AutoSize = true };
    readonly TextBox outBox = new() { Width = 380, PlaceholderText = "Next to the original video" };
    readonly NumericUpDown jobsBox = new() { Minimum = 1, Maximum = 8, Width = 52, TextAlign = HorizontalAlignment.Right };
    readonly CheckBox subfoldersCheck = new() { Text = "Include subfolders when adding a folder", AutoSize = true };
    readonly ListView list = new();
    readonly SlimProgress bar = new();
    readonly Label statusLabel = new() { AutoSize = true, ForeColor = Theme.Muted, Margin = new Padding(0, 0, 0, 0) };
    readonly Button goButton = Theme.PrimaryButton("Compress");
    readonly Button cancelButton = Theme.SecondaryButton("Cancel");
    readonly CheckBox detailsCheck = new() { Text = "Show details", AutoSize = true, Margin = new Padding(8, 9, 0, 0) };
    readonly TextBox logBox = new();

    public MainForm(string[] args)
    {
        startupPaths = args;
        SuspendLayout();
        AutoScaleDimensions = new SizeF(96F, 96F);
        AutoScaleMode = AutoScaleMode.Dpi;
        Text = "The Compactor";
        Icon = Theme.CreateIcon();
        BackColor = Theme.Bg;
        ForeColor = Theme.Text;
        Font = new Font("Segoe UI", 9.75F);
        var area = Screen.PrimaryScreen?.WorkingArea.Size ?? new Size(1920, 1040);
        ClientSize = new Size(Math.Min(1120, area.Width - 40), Math.Min(820, area.Height - 60));
        MinimumSize = new Size(Math.Min(1060, area.Width), Math.Min(680, area.Height));
        StartPosition = FormStartPosition.CenterScreen;
        AllowDrop = true;

        BuildLayout();
        ApplySettings();
        WireEvents();
        UpdateControls();
        ResumeLayout(false);
        PerformLayout();
    }

    static ComboBox Combo(int width) => new()
    {
        DropDownStyle = ComboBoxStyle.DropDownList,
        Width = width,
        Margin = new Padding(0, 3, 6, 0),
    };

    // ================================================================ layout

    void BuildLayout()
    {
        root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 6,
            Padding = new Padding(18, 12, 18, 14), BackColor = Theme.Bg,
        };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));      // header
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));      // drop zone + settings
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));  // queue
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));      // progress
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));      // buttons
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 140)); // details log
        Controls.Add(root);

        var header = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.TopDown, WrapContents = false, Margin = new Padding(0, 0, 0, 10) };
        header.Controls.Add(new Label { Text = "The Compactor", AutoSize = true, Font = new Font("Segoe UI Semibold", 18F), Margin = new Padding(0) });
        header.Controls.Add(new Label
        {
            Text = "Squeeze any video down to a target file size, keeping as much quality as possible.",
            AutoSize = true, ForeColor = Theme.Muted, Margin = new Padding(2, 0, 0, 0),
        });
        root.Controls.Add(header, 0, 0);

        var top = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 2, RowCount = 1, Margin = new Padding(0) };
        top.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 250));
        top.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        drop.Dock = DockStyle.Fill;
        drop.Margin = new Padding(0, 0, 12, 0);
        top.Controls.Add(drop, 0, 0);
        top.Controls.Add(BuildSettings(), 1, 0);
        root.Controls.Add(top, 0, 1);

        list.Dock = DockStyle.Fill;
        list.View = View.Details;
        list.FullRowSelect = true;
        list.HideSelection = false;
        list.ShowItemToolTips = true;
        list.BorderStyle = BorderStyle.None;
        list.BackColor = Theme.Panel;
        list.ForeColor = Theme.Text;
        list.HeaderStyle = ColumnHeaderStyle.Nonclickable;
        list.AllowDrop = true;
        list.Margin = new Padding(0, 12, 0, 10);
        list.Columns.Add("File", 300);
        list.Columns.Add("Length", 70, HorizontalAlignment.Right);
        list.Columns.Add("Size", 90, HorizontalAlignment.Right);
        list.Columns.Add("Estimate", 170);
        list.Columns.Add("Status", 380);
        list.ContextMenuStrip = BuildListMenu();
        root.Controls.Add(list, 0, 2);

        var progress = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 1, RowCount = 2, Margin = new Padding(0, 0, 0, 10) };
        progress.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        bar.Dock = DockStyle.Top;
        bar.Height = 6;
        bar.Margin = new Padding(0, 0, 0, 6);
        progress.Controls.Add(bar, 0, 0);
        progress.Controls.Add(statusLabel, 0, 1);
        root.Controls.Add(progress, 0, 3);

        var buttons = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = false, Margin = new Padding(0, 0, 0, 10) };
        var addFiles = Theme.SecondaryButton("Add files…");
        var addFolder = Theme.SecondaryButton("Add folder…");
        var remove = Theme.SecondaryButton("Remove");
        var clear = Theme.SecondaryButton("Clear finished");
        var openOut = Theme.SecondaryButton("Open output folder");
        addFiles.Click += (_, _) => BrowseFiles();
        addFolder.Click += (_, _) => BrowseFolder();
        remove.Click += (_, _) => RemoveSelected();
        clear.Click += (_, _) => ClearFinished();
        openOut.Click += (_, _) => OpenOutputFolder();
        cancelButton.Margin = new Padding(0, 0, 24, 0);
        buttons.Controls.AddRange([goButton, cancelButton, addFiles, addFolder, remove, clear, openOut, detailsCheck]);
        root.Controls.Add(buttons, 0, 4);

        logBox.Multiline = true;
        logBox.ReadOnly = true;
        logBox.ScrollBars = ScrollBars.Vertical;
        logBox.Dock = DockStyle.Fill;
        logBox.BorderStyle = BorderStyle.None;
        logBox.BackColor = Theme.Panel;
        logBox.ForeColor = Theme.Muted;
        logBox.Font = Theme.MonoFont(8.75F);
        logBox.Margin = new Padding(0);
        root.Controls.Add(logBox, 0, 5);
    }

    Control BuildSettings()
    {
        settingsGrid = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 2,
            BackColor = Theme.Panel, Padding = new Padding(14, 8, 10, 8), Margin = new Padding(0),
        };
        settingsGrid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        settingsGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

        foreach (var p in Presets)
        {
            var rb = new RadioButton
            {
                Text = $"{p} MB", Tag = p, Appearance = Appearance.Button, FlatStyle = FlatStyle.Flat,
                TextAlign = ContentAlignment.MiddleCenter, Size = new Size(66, 30), Margin = new Padding(0, 0, 5, 0),
                BackColor = Theme.Bg, ForeColor = Theme.Text, Cursor = Cursors.Hand, UseVisualStyleBackColor = false,
            };
            rb.FlatAppearance.BorderColor = Theme.Border;
            rb.FlatAppearance.CheckedBackColor = Theme.Accent;
            rb.FlatAppearance.MouseOverBackColor = Theme.PanelHover;
            rb.CheckedChanged += (_, _) => OnPresetChanged(rb);
            presetPanel.Controls.Add(rb);
        }
        sizeBox.Margin = new Padding(8, 4, 4, 0);
        maxBox.Margin = new Padding(4, 4, 4, 0);
        jobsBox.Margin = new Padding(4, 4, 4, 0);
        outBox.Margin = new Padding(0, 4, 6, 0);
        flexCheck.Margin = new Padding(0, 6, 0, 0);
        gpuCheck.Margin = new Padding(8, 6, 0, 0);
        subfoldersCheck.Margin = new Padding(18, 6, 0, 0);

        floorBox.Items.AddRange([
            new Choice<QualityFloor>("Decent quality (720p+)", QualityFloor.Decent),
            new Choice<QualityFloor>("Good quality (1080p+)", QualityFloor.Good),
            new Choice<QualityFloor>("High quality (full res)", QualityFloor.High),
        ]);
        codecBox.Items.AddRange([
            new Choice<VideoCodecChoice>("H.264: plays everywhere", VideoCodecChoice.H264),
            new Choice<VideoCodecChoice>("H.265: ~30% better, newer devices", VideoCodecChoice.H265),
            new Choice<VideoCodecChoice>("AV1: best quality per MB, slowest", VideoCodecChoice.AV1),
        ]);
        speedBox.Items.AddRange([
            new Choice<SpeedChoice>("Fast", SpeedChoice.Fast),
            new Choice<SpeedChoice>("Balanced", SpeedChoice.Balanced),
            new Choice<SpeedChoice>("Max quality (slow)", SpeedChoice.Quality),
        ]);
        resBox.Items.AddRange([
            new Choice<int>("Auto", 0), new Choice<int>("2160p", 2160), new Choice<int>("1440p", 1440),
            new Choice<int>("1080p", 1080), new Choice<int>("720p", 720), new Choice<int>("540p", 540),
            new Choice<int>("480p", 480), new Choice<int>("360p", 360),
        ]);
        fpsBox.Items.AddRange([
            new Choice<FrameRateChoice>("Auto", FrameRateChoice.Auto),
            new Choice<FrameRateChoice>("Keep original (≤60)", FrameRateChoice.Keep),
            new Choice<FrameRateChoice>("30 max", FrameRateChoice.Max30),
            new Choice<FrameRateChoice>("24 max", FrameRateChoice.Max24),
        ]);
        audioBox.Items.AddRange([
            new Choice<AudioChoice>("Auto", AudioChoice.Auto),
            new Choice<AudioChoice>("Remove", AudioChoice.Off),
        ]);

        var browseOut = Theme.SecondaryButton("Browse…");
        var resetOut = Theme.SecondaryButton("Reset");
        browseOut.MinimumSize = resetOut.MinimumSize = new Size(0, 30);
        browseOut.Margin = new Padding(0, 2, 6, 0);
        resetOut.Margin = new Padding(0, 2, 0, 0);
        browseOut.Click += (_, _) => BrowseOutput();
        resetOut.Click += (_, _) => outBox.Text = "";

        AddRow("Target size", presetPanel, sizeBox, Theme.Label("MB", true));
        AddRow("", flexCheck, maxBox, Theme.Label("MB, keeping at least", true), floorBox);
        AddRow("Encoder", codecBox, speedBox, gpuCheck);
        AddRow("Video", Theme.Label("Resolution", true), resBox, Theme.Label("Frame rate", true), fpsBox, Theme.Label("Audio", true), audioBox);
        AddRow("Save to", outBox, browseOut, resetOut);
        AddRow("Batch", Theme.Label("Encode", true), jobsBox, Theme.Label("at the same time", true), subfoldersCheck);

        // The first label in a row shouldn't be indented.
        foreach (Control row in settingsGrid.Controls)
            if (row is FlowLayoutPanel f && f.Controls.Count > 0 && f.Controls[0] is Label l)
                l.Margin = new Padding(0, l.Margin.Top, l.Margin.Right, 0);

        tips.SetToolTip(flexCheck,
            "Flexible size: aim for the target, but if that would drop below the quality you pick,\n" +
            "let the file grow just enough to keep it, never past the max.");
        tips.SetToolTip(gpuCheck, "NVIDIA NVENC: several times faster, but needs a bit more space for the same quality.");
        tips.SetToolTip(jobsBox, "How many videos to encode at once. CPU threads are split between them.\n" +
                                 "More than 1 helps most with lots of short clips or GPU encoding.");
        tips.SetToolTip(resBox, "Auto picks the best resolution for the size. Pick one to force it.");
        tips.SetToolTip(fpsBox, "Auto may lower the frame rate when space is very tight (60 → 30, etc).");
        return settingsGrid;
    }

    void AddRow(string label, params Control[] controls)
    {
        int row = settingsGrid.RowCount++;
        settingsGrid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var flow = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Dock = DockStyle.Fill, Margin = new Padding(0, 3, 0, 3) };
        flow.Controls.AddRange(controls);
        settingsGrid.Controls.Add(new Label
        {
            Text = label, AutoSize = true, ForeColor = Theme.Muted,
            Anchor = AnchorStyles.Left | AnchorStyles.Top, Margin = new Padding(0, 10, 14, 0),
        }, 0, row);
        settingsGrid.Controls.Add(flow, 1, row);
    }

    ContextMenuStrip BuildListMenu()
    {
        var menu = new ContextMenuStrip();
        var show = new ToolStripMenuItem("Show in folder", null, (_, _) => ShowSelectedInFolder());
        var play = new ToolStripMenuItem("Play result", null, (_, _) => PlaySelected());
        var retry = new ToolStripMenuItem("Compress again", null, (_, _) => RetrySelected());
        var remove = new ToolStripMenuItem("Remove", null, (_, _) => RemoveSelected());
        menu.Items.AddRange([show, play, retry, new ToolStripSeparator(), remove]);
        menu.Opening += (_, e) =>
        {
            var sel = SelectedItems();
            if (sel.Count == 0) { e.Cancel = true; return; }
            show.Enabled = play.Enabled = sel.Any(i => i.OutputPath is not null);
            retry.Enabled = sel.Any(i => i.State is ItemState.Done or ItemState.Failed or ItemState.Skipped);
            remove.Enabled = sel.Any(i => i.State != ItemState.Working);
        };
        return menu;
    }

    // ================================================================ events

    void WireEvents()
    {
        foreach (Control c in new Control[] { this, drop, list })
        {
            c.DragEnter += OnDragEnter;
            c.DragOver += OnDragEnter;
            c.DragLeave += (_, _) => drop.Hot = false;
            c.DragDrop += OnDragDrop;
        }
        drop.Click += (_, _) => BrowseFiles();

        sizeBox.ValueChanged += (_, _) => OnSizeChanged();
        flexCheck.CheckedChanged += (_, _) => { UpdateControls(); OptionsChanged(); };
        maxBox.ValueChanged += (_, _) => OptionsChanged();
        foreach (var cb in new[] { floorBox, codecBox, speedBox, resBox, fpsBox, audioBox })
            cb.SelectedIndexChanged += (_, _) => { UpdateGpuCheck(); OptionsChanged(); };
        gpuCheck.CheckedChanged += (_, _) => OptionsChanged();

        goButton.Click += async (_, _) => await StartAsync();
        cancelButton.Click += (_, _) =>
        {
            cts?.Cancel();
            statusLabel.Text = "Canceling…";
        };
        detailsCheck.CheckedChanged += (_, _) => root.RowStyles[5].Height = detailsCheck.Checked ? 140 : 0;

        list.DoubleClick += (_, _) => OnRowActivated();
        list.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Delete) RemoveSelected();
            else if (e.KeyCode == Keys.A && e.Control) foreach (ListViewItem r in list.Items) r.Selected = true;
        };
        list.Resize += (_, _) => FitLastColumn();
    }

    void FitLastColumn()
    {
        if (list.Columns.Count == 0) return;
        int used = 0;
        for (int i = 0; i < list.Columns.Count - 1; i++) used += list.Columns[i].Width;
        int rest = list.ClientSize.Width - used - 2;
        if (rest > 120) list.Columns[ColStatus].Width = rest;
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        int on = 1; // dark title bar
        _ = DwmSetWindowAttribute(Handle, 20, ref on, sizeof(int));
    }

    protected override async void OnShown(EventArgs e)
    {
        base.OnShown(e);
        FitLastColumn();
        if (compressor is null)
        {
            statusLabel.Text = "ffmpeg wasn't found, so nothing can be compressed yet. Click Compress for setup help.";
            ShowFfmpegHelp();
        }
        else
        {
            Log(null, $"Using {compressor.Ffmpeg}");
            Compressor.CleanupStaleTemp();
            statusLabel.Text = "Add some videos to get started.";
            gpuCheck.Text = "Use NVIDIA GPU (checking…)";
            gpuCheck.Enabled = false;
            await compressor.DetectGpuAsync();
            UpdateGpuCheck();
            OptionsChanged();
        }
        if (startupPaths.Length > 0) AddPaths(startupPaths);
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (running && e.CloseReason == CloseReason.UserClosing &&
            MessageBox.Show(this, "Videos are still being compressed. Stop and quit?", "The Compactor",
                MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes)
        {
            e.Cancel = true;
            return;
        }
        cts?.Cancel();
        SaveSettings();
        base.OnFormClosing(e);
    }

    void OnDragEnter(object? sender, DragEventArgs e)
    {
        bool files = e.Data?.GetDataPresent(DataFormats.FileDrop) == true;
        e.Effect = files ? DragDropEffects.Copy : DragDropEffects.None;
        drop.Hot = files;
    }

    void OnDragDrop(object? sender, DragEventArgs e)
    {
        drop.Hot = false;
        if (e.Data?.GetData(DataFormats.FileDrop) is string[] paths) AddPaths(paths);
    }

    void OnPresetChanged(RadioButton rb)
    {
        if (syncing || !rb.Checked) return;
        syncing = true;
        sizeBox.Value = (decimal)(double)rb.Tag!;
        syncing = false;
        OnSizeChanged();
    }

    void OnSizeChanged()
    {
        if (!syncing)
        {
            syncing = true;
            foreach (RadioButton rb in presetPanel.Controls)
                rb.Checked = (decimal)(double)rb.Tag! == sizeBox.Value;
            syncing = false;
        }
        if (maxBox.Value <= sizeBox.Value) maxBox.Value = Math.Min(maxBox.Maximum, Math.Ceiling(sizeBox.Value * 5));
        OptionsChanged();
    }

    void OptionsChanged()
    {
        var o = ReadOptions();
        foreach (var it in items) UpdateEstimate(it, o);
    }

    // ================================================================ options

    CompressOptions ReadOptions() => new()
    {
        TargetMB = (double)sizeBox.Value,
        MaxMB = flexCheck.Checked ? (double)maxBox.Value : null,
        Floor = Selected<QualityFloor>(floorBox),
        Codec = Selected<VideoCodecChoice>(codecBox),
        Speed = Selected<SpeedChoice>(speedBox),
        UseGpu = gpuCheck.Checked && gpuCheck.Enabled,
        Resolution = Selected<int>(resBox) is > 0 and var r ? r : null,
        FrameRate = Selected<FrameRateChoice>(fpsBox),
        Audio = Selected<AudioChoice>(audioBox),
        OutputFolder = string.IsNullOrWhiteSpace(outBox.Text) ? null : outBox.Text.Trim(),
    };

    static T Selected<T>(ComboBox c) => c.SelectedItem is Choice<T> ch ? ch.Value : default!;

    static void Select<T>(ComboBox c, T value)
    {
        for (int i = 0; i < c.Items.Count; i++)
            if (c.Items[i] is Choice<T> ch && EqualityComparer<T>.Default.Equals(ch.Value, value)) { c.SelectedIndex = i; return; }
        if (c.Items.Count > 0) c.SelectedIndex = 0;
    }

    void ApplySettings()
    {
        var s = settings;
        sizeBox.Value = Math.Clamp((decimal)s.TargetMB, sizeBox.Minimum, sizeBox.Maximum);
        maxBox.Value = Math.Clamp((decimal)s.MaxMB, maxBox.Minimum, maxBox.Maximum);
        flexCheck.Checked = s.FlexibleEnabled;
        Select(floorBox, s.Floor);
        Select(codecBox, s.Codec);
        Select(speedBox, s.Speed);
        Select(resBox, s.Resolution);
        Select(fpsBox, s.FrameRate);
        Select(audioBox, s.Audio);
        gpuCheck.Checked = s.UseGpu;
        outBox.Text = s.OutputFolder;
        jobsBox.Value = Math.Clamp(s.Jobs, 1, 8);
        subfoldersCheck.Checked = s.IncludeSubfolders;
        detailsCheck.Checked = s.ShowDetails;
        root.RowStyles[5].Height = s.ShowDetails ? 140 : 0;
        syncing = true;
        foreach (RadioButton rb in presetPanel.Controls) rb.Checked = (decimal)(double)rb.Tag! == sizeBox.Value;
        syncing = false;
    }

    void SaveSettings()
    {
        var o = ReadOptions();
        settings.TargetMB = o.TargetMB;
        settings.FlexibleEnabled = flexCheck.Checked;
        settings.MaxMB = (double)maxBox.Value;
        settings.Floor = o.Floor;
        settings.Codec = o.Codec;
        settings.Speed = o.Speed;
        settings.UseGpu = gpuCheck.Checked;
        settings.Resolution = o.Resolution ?? 0;
        settings.FrameRate = o.FrameRate;
        settings.Audio = o.Audio;
        settings.OutputFolder = outBox.Text.Trim();
        settings.Jobs = (int)jobsBox.Value;
        settings.IncludeSubfolders = subfoldersCheck.Checked;
        settings.ShowDetails = detailsCheck.Checked;
        settings.Save();
    }

    void UpdateGpuCheck()
    {
        if (compressor is null) return;
        var gpu = compressor.Gpu;
        var codec = Selected<VideoCodecChoice>(codecBox);
        if (!gpu.Any) { gpuCheck.Enabled = false; gpuCheck.Text = "NVIDIA GPU not found"; }
        else if (codec == VideoCodecChoice.AV1) { gpuCheck.Enabled = false; gpuCheck.Text = "GPU can't do AV1"; }
        else { gpuCheck.Enabled = !running; gpuCheck.Text = "Use NVIDIA GPU (much faster)"; }
    }

    void UpdateControls()
    {
        goButton.Enabled = !running;
        cancelButton.Enabled = running;
        settingsGrid.Enabled = !running;
        maxBox.Enabled = floorBox.Enabled = flexCheck.Checked;
    }

    // ================================================================ queue

    void AddPaths(IEnumerable<string> paths)
    {
        var files = VideoFiles.Expand(paths, subfoldersCheck.Checked);
        int added = 0;
        foreach (var f in files)
        {
            if (items.Any(i => i.State is ItemState.Waiting or ItemState.Working &&
                               string.Equals(i.Path, f.Path, StringComparison.OrdinalIgnoreCase)))
                continue;
            AddItem(f);
            added++;
        }
        if (added == 0)
            statusLabel.Text = files.Count == 0 ? "No videos found there." : "Those videos are already in the list.";
        else if (!running)
            statusLabel.Text = $"{items.Count(i => i.State == ItemState.Waiting)} video(s) ready. Press Compress when you're set.";
        FitLastColumn();
    }

    void AddItem(InputFile f)
    {
        var it = new QueueItem(f.Path, f.RelativeDir);
        long size = 0;
        try { size = new FileInfo(f.Path).Length; } catch (Exception) { }
        it.Row.Text = it.Name;
        it.Row.SubItems.AddRange(["…", Fmt.Size(size), "…", "Waiting"]);
        it.Row.ToolTipText = f.Path;
        it.Row.Tag = it;
        items.Add(it);
        list.Items.Add(it.Row);
        _ = ProbeItemAsync(it);
    }

    async Task ProbeItemAsync(QueueItem it)
    {
        if (compressor is null) return;
        await probeGate.WaitAsync();
        try
        {
            it.Info = await Task.Run(() => compressor.ProbeAsync(it.Path));
        }
        catch (Exception ex)
        {
            if (it.State == ItemState.Waiting)
            {
                it.State = ItemState.Failed;
                SetStatus(it, "✗ " + (ex is CompactorException ? ex.Message : "Can't read this file"));
            }
        }
        finally { probeGate.Release(); }

        if (IsDisposed) return;
        if (it.Info is { } m)
        {
            it.Row.SubItems[ColLength].Text = Fmt.Duration(m.Duration);
            if (m.Video is null && it.State == ItemState.Waiting)
            {
                it.State = ItemState.Failed;
                SetStatus(it, "✗ No video in this file");
            }
        }
        UpdateEstimate(it, ReadOptions());
    }

    void UpdateEstimate(QueueItem it, CompressOptions o)
    {
        string text;
        var m = it.Info;
        if (m is null) text = it.State == ItemState.Failed ? "" : "…";
        else if (m.Video is null || m.Duration < 0.1) text = "";
        else if (m.SizeBytes <= o.TargetBytes && EncodePlanner.IsShareable(m)) text = "already small enough";
        else if (EncodePlanner.Preview(m, o, compressor?.Gpu ?? GpuSupport.None) is not { } p) text = "";
        else if (p.VideoBps < EncodePlanner.MinVideoBps) text = $"too small (min ~{EncodePlanner.MinimumMB(m):0.#} MB)";
        else
        {
            string res = $"~{Math.Min(p.Video.Width, p.Video.Height)}p{Math.Round(p.Video.Fps)}";
            text = o.Flexible && p.TargetBytes > o.TargetBytes ? $"{res}, ~{Math.Ceiling(p.TargetBytes / 1e6)} MB" : res;
        }
        it.Row.SubItems[ColEstimate].Text = text;
    }

    void SetStatus(QueueItem it, string text)
    {
        it.Message = text;
        it.Row.SubItems[ColStatus].Text = text;
        var color = it.State switch
        {
            ItemState.Done => Theme.Good,
            ItemState.Failed => Theme.Bad,
            ItemState.Skipped => Theme.Muted,
            _ => Theme.Text,
        };
        if (it.Row.ForeColor != color) it.Row.ForeColor = color;
    }

    List<QueueItem> SelectedItems() => list.SelectedItems.Cast<ListViewItem>().Select(r => (QueueItem)r.Tag!).ToList();

    void RemoveSelected()
    {
        foreach (var it in SelectedItems().Where(i => i.State != ItemState.Working))
        {
            items.Remove(it);
            list.Items.Remove(it.Row);
        }
    }

    void ClearFinished()
    {
        foreach (var it in items.Where(i => i.State is ItemState.Done or ItemState.Skipped or ItemState.Failed).ToList())
        {
            items.Remove(it);
            list.Items.Remove(it.Row);
        }
    }

    void RetrySelected()
    {
        foreach (var it in SelectedItems().Where(i => i.State is ItemState.Done or ItemState.Failed or ItemState.Skipped))
        {
            it.State = ItemState.Waiting;
            it.Fraction = 0;
            SetStatus(it, "Waiting");
        }
    }

    void OnRowActivated()
    {
        var it = SelectedItems().FirstOrDefault();
        if (it is null) return;
        if (it.OutputPath is not null) ShowInFolder(it.OutputPath);
        else if (it.State == ItemState.Failed)
            MessageBox.Show(this, it.Message.TrimStart('✗', ' '), it.Name, MessageBoxButtons.OK, MessageBoxIcon.Warning);
    }

    void ShowSelectedInFolder()
    {
        if (SelectedItems().FirstOrDefault(i => i.OutputPath is not null)?.OutputPath is string p) ShowInFolder(p);
    }

    void PlaySelected()
    {
        if (SelectedItems().FirstOrDefault(i => i.OutputPath is not null)?.OutputPath is string p && File.Exists(p))
            Process.Start(new ProcessStartInfo(p) { UseShellExecute = true });
    }

    static void ShowInFolder(string path)
    {
        if (File.Exists(path)) Process.Start("explorer.exe", $"/select,\"{path}\"");
    }

    void OpenOutputFolder()
    {
        string? dir = !string.IsNullOrWhiteSpace(outBox.Text) ? outBox.Text.Trim()
            : items.LastOrDefault(i => i.OutputPath is not null)?.OutputPath is string p ? Path.GetDirectoryName(p)
            : items.LastOrDefault() is { } last ? Path.GetDirectoryName(last.Path) : null;
        if (dir is not null && Directory.Exists(dir))
            Process.Start(new ProcessStartInfo(dir) { UseShellExecute = true });
        else
            statusLabel.Text = "No output folder yet.";
    }

    void BrowseFiles()
    {
        using var dlg = new OpenFileDialog
        {
            Title = "Choose videos to compress",
            Multiselect = true,
            Filter = "Videos|" + string.Join(';', VideoFiles.Extensions.Select(e => "*" + e)) + "|All files|*.*",
        };
        if (dlg.ShowDialog(this) == DialogResult.OK) AddPaths(dlg.FileNames);
    }

    void BrowseFolder()
    {
        using var dlg = new FolderBrowserDialog
        {
            Description = "Choose a folder of videos" + (subfoldersCheck.Checked ? " (subfolders included)" : ""),
            UseDescriptionForTitle = true,
        };
        if (dlg.ShowDialog(this) == DialogResult.OK) AddPaths([dlg.SelectedPath]);
    }

    void BrowseOutput()
    {
        using var dlg = new FolderBrowserDialog { Description = "Where should compressed videos go?", UseDescriptionForTitle = true };
        if (Directory.Exists(outBox.Text)) dlg.InitialDirectory = outBox.Text;
        if (dlg.ShowDialog(this) == DialogResult.OK) outBox.Text = dlg.SelectedPath;
    }

    // ================================================================ running

    async Task StartAsync()
    {
        if (compressor is null) { ShowFfmpegHelp(); return; }
        if (running) return;
        if (!items.Any(i => i.State == ItemState.Waiting))
        {
            if (items.Count == 0) BrowseFiles();
            else statusLabel.Text = "Nothing waiting. Add more videos, or right-click one and choose \"Compress again\".";
            if (!items.Any(i => i.State == ItemState.Waiting)) return;
        }

        var o = ReadOptions();
        if (o.MaxMB is double max && max <= o.TargetMB)
        {
            MessageBox.Show(this, "The max size has to be bigger than the target size.", "The Compactor",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        if (o.OutputFolder is string folder)
        {
            try { Directory.CreateDirectory(folder); }
            catch (Exception ex)
            {
                MessageBox.Show(this, $"Can't use that output folder:\n{ex.Message}", "The Compactor",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
        }
        int jobs = (int)jobsBox.Value;
        o.Threads = jobs > 1 ? Math.Max(2, Environment.ProcessorCount / jobs) : 0;
        SaveSettings();

        running = true;
        finishedThisRun = 0;
        cts = new CancellationTokenSource();
        runClock.Restart();
        UpdateControls();
        UpdateGpuCheck();
        bar.Value = 0;
        Log(null, $"--- Target {o.TargetMB:0.##} MB" +
                  (o.MaxMB is double mx ? $" (up to {mx:0.##} MB for {o.Floor.ToString().ToLowerInvariant()} quality)" : "") +
                  $" · {codecBox.Text} · {speedBox.Text}" + (o.UseGpu ? " · GPU" : "") + (jobs > 1 ? $" · {jobs} at once" : ""));

        var token = cts.Token;
        try
        {
            await Task.WhenAll(Enumerable.Range(0, jobs).Select(_ => WorkerAsync(o, token)));
        }
        finally
        {
            bool canceled = token.IsCancellationRequested;
            running = false;
            cts.Dispose();
            cts = null;
            runClock.Stop();
            UpdateControls();
            UpdateGpuCheck();
            taskbar.Clear(Handle);
            Text = "The Compactor";

            int failed = items.Count(i => i.State == ItemState.Failed);
            if (canceled)
                statusLabel.Text = "Canceled. Unfinished videos are back to Waiting.";
            else
            {
                bar.Value = 1;
                statusLabel.Text = $"All done: {finishedThisRun} video(s) in {Fmt.Duration(runClock.Elapsed.TotalSeconds)}" +
                                   (failed > 0 ? $", {failed} failed (double-click one to see why)." : ".");
                SystemSounds.Asterisk.Play();
                if (!ContainsFocus) FlashWindow(Handle, true);
            }
        }
    }

    async Task WorkerAsync(CompressOptions o, CancellationToken ct)
    {
        // Runs on the UI thread between awaits, so picking the next item can't race.
        while (!ct.IsCancellationRequested && items.FirstOrDefault(i => i.State == ItemState.Waiting) is { } it)
        {
            it.State = ItemState.Working;
            await ProcessItemAsync(it, o, ct);
        }
    }

    async Task ProcessItemAsync(QueueItem it, CompressOptions baseOptions, CancellationToken ct)
    {
        it.Fraction = 0;
        it.OutputPath = null;
        SetStatus(it, "Starting…");
        var o = baseOptions.Clone();
        if (o.OutputFolder is not null && !string.IsNullOrEmpty(it.RelativeDir))
            o.OutputFolder = Path.Combine(o.OutputFolder, it.RelativeDir);

        var progress = new Progress<CompressProgress>(p =>
        {
            if (it.State != ItemState.Working) return;
            it.Fraction = p.Fraction;
            SetStatus(it, $"{p.Stage} · {p.Fraction * 100:0}%" + (p.Speed > 0 ? $" · {p.Speed:0.0}× speed" : ""));
            UpdateOverall();
        });

        try
        {
            var r = await Task.Run(() => compressor!.CompressAsync(it.Path, o, progress, msg => Log(it.Name, msg), ct), ct);
            if (r.Skipped)
            {
                it.State = ItemState.Skipped;
                SetStatus(it, "Skipped: " + r.Summary);
            }
            else
            {
                it.State = ItemState.Done;
                it.OutputPath = r.OutputPath;
                SetStatus(it, "✓ " + r.Summary);
            }
            finishedThisRun++;
        }
        catch (OperationCanceledException)
        {
            it.State = ItemState.Waiting;
            SetStatus(it, "Waiting (canceled)");
        }
        catch (Exception ex)
        {
            it.State = ItemState.Failed;
            string msg = ex is CompactorException ? ex.Message : "Unexpected error: " + ex.Message;
            SetStatus(it, "✗ " + msg);
            Log(it.Name, "FAILED: " + msg);
            finishedThisRun++;
        }
        it.Fraction = 1;
        UpdateOverall();
    }

    void UpdateOverall()
    {
        if (!running) return;
        int working = 0, waiting = 0;
        double partial = 0;
        foreach (var i in items)
        {
            if (i.State == ItemState.Working) { working++; partial += i.Fraction; }
            else if (i.State == ItemState.Waiting) waiting++;
        }
        double total = finishedThisRun + working + waiting;
        if (total <= 0) return;
        double f = (finishedThisRun + partial) / total;
        bar.Value = f;
        taskbar.Set(Handle, f);
        Text = $"{f * 100:0}% · The Compactor";
        string eta = f > 0.02 && runClock.Elapsed.TotalSeconds > 5
            ? $" · about {Fmt.Duration(runClock.Elapsed.TotalSeconds * (1 - f) / f)} left"
            : "";
        statusLabel.Text = $"{working} compressing · {waiting} waiting · {finishedThisRun} finished · {f * 100:0}%{eta}";
    }

    void Log(string? file, string message)
    {
        if (IsDisposed || !IsHandleCreated) return;
        if (InvokeRequired)
        {
            try { BeginInvoke(() => Log(file, message)); } catch (Exception) { }
            return;
        }
        if (logBox.TextLength > 400_000) logBox.Text = logBox.Text[^200_000..];
        logBox.AppendText((file is null ? "" : file + " › ") + message + Environment.NewLine);
    }

    void ShowFfmpegHelp() => MessageBox.Show(this,
        "The Compactor uses ffmpeg to do the actual encoding, and it couldn't find it.\n\n" +
        "Install it by running this in a terminal, then restart The Compactor:\n\n" +
        "    winget install Gyan.FFmpeg\n\n" +
        "Or copy ffmpeg.exe and ffprobe.exe into the same folder as TheCompactor.exe.",
        "ffmpeg not found", MessageBoxButtons.OK, MessageBoxIcon.Information);

    [DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    [DllImport("user32.dll")]
    static extern bool FlashWindow(IntPtr hwnd, bool invert);
}
