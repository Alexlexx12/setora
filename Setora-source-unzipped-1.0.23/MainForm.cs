using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace Setora.Native;

internal sealed class MainForm : Form
{
    [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)]
    private static extern int SetWindowTheme(IntPtr windowHandle, string? appName, string? idList);
    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr windowHandle, int attribute, ref int value, int valueSize);

    private static readonly Color Window = Color.FromArgb(17, 17, 17);
    private static readonly Color Deck = Color.FromArgb(36, 38, 39);
    private static readonly Color Dark = Color.FromArgb(22, 23, 24);
    private static readonly Color Tile = Color.FromArgb(60, 62, 63);
    private static readonly Color Orange = Color.FromArgb(206, 121, 0);
    private static readonly Color Accent = Color.FromArgb(0, 80, 82);
    private static readonly Color TextColor = Color.FromArgb(238, 238, 238);

    private readonly SetPane _left;
    private readonly SetPane _right;
    private readonly Label _status;
    private readonly Label _midiStatus;
    private readonly ComboBox _midiDevices;
    private readonly ComboBox _midiChannels;
    private readonly MidiPreview _midiPreview = new();
    private readonly TableLayoutPanel _root;
    private readonly Control _midiPanel;
    private readonly Control _statusPanel;
    private readonly List<MergeToneRequest> _mergeQueue = new();
    private readonly List<MergeKbdSetRequest> _kbdMergeQueue = new();
    private ProgramEntry? _selectedProgram;
    private SetPane? _selectedPane;
    private bool _mergeBusy;

    public MainForm()
    {
        Text = "Setora — PA4X Set Manager";
        MinimumSize = new Size(1100, 600);
        Size = new Size(1580, 760);
        FormBorderStyle = FormBorderStyle.Sizable;
        MaximizeBox = true;
        WindowState = FormWindowState.Maximized;
        BackColor = Window;
        ForeColor = TextColor;
        Font = new Font("Tahoma", 9F, FontStyle.Bold);
        StartPosition = FormStartPosition.CenterScreen;

        _root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 3,
            BackColor = Window,
            Padding = new Padding(8)
        };
_root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        _root.RowStyles.Add(new RowStyle(SizeType.Absolute, 0));
        _root.RowStyles.Add(new RowStyle(SizeType.Absolute, 38));
        Controls.Add(_root);

        var pair = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, BackColor = Window };
        pair.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        pair.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        _left = new SetPane("A", LoadSet, QueueProgram, SelectProgram, SaveMergedSet, CreateOwnSet, GenerateReport, CopyFromOtherSet, ToggleExpertMode);
        _right = new SetPane("B", LoadSet, QueueProgram, SelectProgram, SaveMergedSet, CreateOwnSet, GenerateReport, CopyFromOtherSet, ToggleExpertMode);
        pair.Controls.Add(_left, 0, 0);
        pair.Controls.Add(_right, 1, 0);
        _root.Controls.Add(pair, 0, 0);

        var midi = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            BackColor = Dark,
            WrapContents = false,
            AutoScroll = true,
            Padding = new Padding(7, 6, 4, 2),
            Margin = new Padding(0, 5, 0, 0)
        };
        midi.Controls.Add(new Label { Text = "MIDI OUT", ForeColor = Color.Silver, AutoSize = true, Margin = new Padding(1, 8, 6, 0) });
        _midiDevices = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 205, BackColor = Tile, ForeColor = TextColor, FlatStyle = FlatStyle.Flat, Margin = new Padding(0, 2, 4, 0) };
        _midiDevices.SelectedIndexChanged += MidiDeviceSelectionChanged;
        midi.Controls.Add(_midiDevices);
        var refresh = MakeButton("⟳", Tile); refresh.Size = new Size(34, 32); refresh.Click += (_, _) => RefreshMidiDevices(); midi.Controls.Add(refresh);
        midi.Controls.Add(new Label { Text = "CH", ForeColor = Color.Silver, AutoSize = true, Margin = new Padding(6, 8, 3, 0) });
        _midiChannels = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 54, BackColor = Tile, ForeColor = TextColor, FlatStyle = FlatStyle.Flat, Margin = new Padding(0, 2, 7, 0) };
        for (var channel = 1; channel <= 16; channel++) _midiChannels.Items.Add(channel);
        _midiChannels.SelectedIndex = 0;
        _midiChannels.SelectedIndexChanged += (_, _) =>
        {
            _midiPreview.SetChannel(_midiChannels.SelectedIndex + 1);
            if (_selectedProgram is not null && _selectedPane is not null) SelectProgram(_selectedProgram, _selectedPane);
        };
        midi.Controls.Add(_midiChannels);
        var notes = new[] { "C4", "C#", "D", "D#", "E", "F", "F#", "G", "G#", "A", "A#", "B", "C5" };
        for (var i = 0; i < notes.Length; i++)
        {
            var note = 60 + i;
            var black = notes[i].Contains('#');
            var key = MakeButton(notes[i], black ? Color.FromArgb(23, 23, 24) : Color.FromArgb(224, 224, 224));
            key.ForeColor = black ? TextColor : Color.FromArgb(28, 28, 28);
            key.Size = new Size(38, 31);
            key.Margin = new Padding(1, 0, 1, 0);
            key.MouseDown += (_, _) => PlayMidiNote(note);
            key.MouseUp += (_, _) => StopMidiNote(note);
            key.MouseLeave += (_, _) => StopMidiNote(note);
            midi.Controls.Add(key);
        }
        _midiPanel = midi;
        midi.Visible = false;
        _root.Controls.Add(midi, 0, 1);

        var statusPanel = new Panel { Dock = DockStyle.Fill, BackColor = Window, Padding = new Padding(2, 4, 0, 0) };
        _status = new Label
        {
            Text = "Deschide două seturi, alege SOUND și trage un singur ton în celălalt panou.",
            Dock = DockStyle.Fill,
            ForeColor = Color.FromArgb(185, 185, 185),
            TextAlign = ContentAlignment.MiddleLeft,
            AutoEllipsis = true,
            Font = new Font("Tahoma", 8.5F)
        };
        _midiStatus = new Label
        {
            Text = "Audiția folosește PA4X prin MIDI OUT. Încarcă pe clapă setul cu tonul selectat.",
            Dock = DockStyle.Right,
            Width = 370,
            ForeColor = Color.FromArgb(145, 145, 145),
            TextAlign = ContentAlignment.MiddleRight,
            AutoEllipsis = true,
            Font = new Font("Tahoma", 8F)
        };
        statusPanel.Controls.Add(_status);
        statusPanel.Controls.Add(_midiStatus);
        _statusPanel = statusPanel;
        statusPanel.Visible = true;
        _root.Controls.Add(statusPanel, 0, 2);

        RefreshMidiDevices();
        FormClosed += (_, _) => _midiPreview.Dispose();
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        var useDarkTitleBar = 1;
        _ = DwmSetWindowAttribute(Handle, 20, ref useDarkTitleBar, sizeof(int));
    }

    private void LoadSet(SetPane pane)
    {
        var choice = MessageBox.Show(this,
            "Da = deschide un folder .SET\nNu = deschide un ZIP cu setul",
            "Deschide SET", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question);
        if (choice == DialogResult.Yes) LoadSetFolder(pane);
        else if (choice == DialogResult.No) LoadSetZip(pane);
    }

    private void LoadSetFolder(SetPane pane)
    {
        using var dialog = new FolderBrowserDialog { Description = "Alege folderul .SET (sau folderul care îl conține)" };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        LoadSetPath(pane, dialog.SelectedPath);
    }

    private void LoadSetZip(SetPane pane)
    {
        using var dialog = new OpenFileDialog { Title = "Alege arhiva ZIP a setului", Filter = "Arhivă ZIP (*.zip)|*.zip", CheckFileExists = true };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        string? selectedRoot = null;
        try
        {
            var roots = KorgSetReader.GetZipSetRoots(dialog.FileName);
            if (roots.Count > 1)
            {
                using var choice = new Form { Text = "Alege setul din arhivă", Width = 520, Height = 330, StartPosition = FormStartPosition.CenterParent, BackColor = Deck, ForeColor = TextColor };
                var list = new ListBox { Dock = DockStyle.Fill, BackColor = Tile, ForeColor = TextColor, Font = Font, IntegralHeight = false };
                list.Items.AddRange(roots.Cast<object>().ToArray());
                list.SelectedIndex = 0;
                var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 48, FlowDirection = FlowDirection.RightToLeft, BackColor = Deck };
                var open = MakeButton("DESCHIDE", Orange); open.DialogResult = DialogResult.OK;
                var cancel = MakeButton("ANULEAZĂ", Tile); cancel.DialogResult = DialogResult.Cancel;
                buttons.Controls.Add(open); buttons.Controls.Add(cancel);
                choice.Controls.Add(list); choice.Controls.Add(buttons); choice.AcceptButton = open; choice.CancelButton = cancel;
                if (choice.ShowDialog(this) != DialogResult.OK || list.SelectedItem is not string selected) return;
                selectedRoot = selected;
            }
            var archivePath = dialog.FileName;
            _ = LoadSetAsync(pane, () => selectedRoot is null
                ? (roots.Count == 0 ? KorgSetReader.Load(archivePath) : KorgSetReader.LoadZipSet(archivePath, roots[0]))
                : KorgSetReader.LoadZipSet(archivePath, selectedRoot));
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "Setora", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
    }

    private void LoadSetPath(SetPane pane, string path) => _ = LoadSetAsync(pane, () => KorgSetReader.Load(path));

    private async Task LoadSetAsync(SetPane pane, Func<KorgSet> load)
    {
        if (_mergeBusy) return;
        if (pane.LoadedSet is { } current && IsQueuedDestination(current))
        {
            MessageBox.Show(this, "Acest panou conține mutări nesalvate. Apasă Save înainte să înlocuiești setul, ca să nu pierzi ce ai pus în coadă.", "Mutări în așteptare", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        _mergeBusy = true;
        using var loading = CreateLoadingDialog("DESCHID SET-UL", "Citesc băncile și organizarea din fișiere…");
        loading.Show(this);
        try
        {
            ShowSet(pane, await Task.Run(load), clearMergeQueue: false);
            pane.IsWorkingSet = pane.LoadedSet is { } opened && KorgSetMerger.IsWorkingSet(opened);
            if (_mergeQueue.Count > 0 || _kbdMergeQueue.Count > 0)
                _status.Text = "Setul din acest panou s-a schimbat; mutările nesalvate din celălalt panou au rămas în coadă. Salvează-le înainte să adaugi dintr-un alt set.";
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "Setora", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
        finally { loading.Close(); _mergeBusy = false; }
    }

    private bool IsQueuedDestination(KorgSet set) =>
        _mergeQueue.Any(item => SameSet(item.DestinationSet, set))
        || _kbdMergeQueue.Any(item => SameSet(item.DestinationSet, set));

    private void ShowSet(SetPane pane, KorgSet set, string? category = null, string? bankFile = null, int? slot = null, bool clearMergeQueue = true, bool showWarnings = true)
    {
        if (clearMergeQueue)
        {
            _mergeQueue.Clear();
            _kbdMergeQueue.Clear();
            _left.ClearQueued();
            _right.ClearQueued();
        }
        pane.ShowSet(set, category, bankFile, slot);
        _status.Text = $"{set.DisplayName}: {set.SoundBanks.Sum(b => b.Programs.Count)} tonuri citite din {set.SoundBanks.Count} bănci.";
        if (showWarnings && set.LoadWarnings is { Count: > 0 } warnings)
        {
            var details = string.Join(Environment.NewLine, warnings.Take(8));
            if (warnings.Count > 8) details += Environment.NewLine + $"… și încă {warnings.Count - 8} bănci.";
            MessageBox.Show(this, details, "Unele bănci nu au putut fi citite", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private KorgSet? LoadZipSetChoice(string path)
    {
        var roots = KorgSetReader.GetZipSetRoots(path);
        if (roots.Count == 0) return KorgSetReader.Load(path);
        if (roots.Count == 1) return KorgSetReader.LoadZipSet(path, roots[0]);

        using var dialog = new Form { Text = "Alege setul din arhivă", Width = 520, Height = 330, StartPosition = FormStartPosition.CenterParent, BackColor = Deck, ForeColor = TextColor };
        var list = new ListBox { Dock = DockStyle.Fill, BackColor = Tile, ForeColor = TextColor, Font = Font, IntegralHeight = false };
        list.Items.AddRange(roots.Cast<object>().ToArray());
        list.SelectedIndex = 0;
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 48, FlowDirection = FlowDirection.RightToLeft, BackColor = Deck };
        var open = MakeButton("DESCHIDE", Orange); open.DialogResult = DialogResult.OK;
        var cancel = MakeButton("ANULEAZĂ", Tile); cancel.DialogResult = DialogResult.Cancel;
        buttons.Controls.Add(open); buttons.Controls.Add(cancel);
        dialog.Controls.Add(list); dialog.Controls.Add(buttons); dialog.AcceptButton = open; dialog.CancelButton = cancel;
        if (dialog.ShowDialog(this) != DialogResult.OK || list.SelectedItem is not string selected) return null;
        return KorgSetReader.LoadZipSet(path, selected);
    }

    private void QueueProgram(ProgramEntry program, SetPane destination, int destinationSlot)
    {
        if (_mergeBusy) return;
        var source = FindLoadedSet(program);
        var target = destination.LoadedSet;
        var targetBank = destination.SelectedBankFile;
        if (source is null || target is null || targetBank is null)
        {
            MessageBox.Show(this, "Încarcă ambele seturi și selectează banca de sunete destinație.", "Setora");
            return;
        }
        if (program.KbdSetRecord is not null)
        {
            if (destination.SelectedCategory != "KBD SET")
            {
                MessageBox.Show(this, "Trage KBD SET-ul într-o bancă KBD SET din panoul destinație.", "Setora");
                return;
            }
            if (_mergeQueue.Count > 0)
            {
                MessageBox.Show(this, "Salvează tonurile aflate în coadă înainte de copierea unui KBD SET.", "Setora");
                return;
            }
            if (destinationSlot > 48)
            {
                MessageBox.Show(this, "Banca KBD SET selectată are maximum 48 de poziții.", "Setora");
                return;
            }
            if (_kbdMergeQueue.Count > 0 && (_kbdMergeQueue.Any(item => !SameSet(item.DestinationSet, target))
                || _kbdMergeQueue.Any(item => !SameSet(item.SourceSet, source))))
            {
                MessageBox.Show(this, "Un merge KBD SET poate combina mai multe poziții din același SET sursă într-un singur SET nou.", "Setora");
                return;
            }
            _kbdMergeQueue.RemoveAll(item => SameSet(item.DestinationSet, target)
                && item.DestinationBankFile.Equals(targetBank, StringComparison.OrdinalIgnoreCase)
                && item.DestinationSlot == destinationSlot);
            _kbdMergeQueue.Add(new MergeKbdSetRequest(program, source, target, targetBank, destinationSlot));
            destination.AddQueued(program, destinationSlot, targetBank);
            _status.Text = $"Import complet în curs: {program.Name} → {targetBank}, poziția {destinationSlot}.";
            StartDroppedImport(destination, target);
            return;
        }
        if (_kbdMergeQueue.Count > 0)
        {
            MessageBox.Show(this, "Salvează KBD SET-urile aflate în coadă înainte să adaugi tonuri SOUND.", "Setora");
            return;
        }
        if (destination.SelectedCategory != "SOUND")
        {
            MessageBox.Show(this, "Pentru mutarea unui KBD SET, selectează KBD SET în ambele panouri.", "Setora");
            return;
        }
        if (_mergeQueue.Count > 0 && _mergeQueue.Any(item => !SameSet(item.DestinationSet, target)))
        {
            MessageBox.Show(this, "Salvează merge-ul curent înainte să alegi alt set destinație.", "Setora");
            return;
        }
        if (program.SoundRecord is null || !program.SoundRecord.IsValidated)
        {
            MessageBox.Show(this, "Acest ton are un format PCG pe care Setora nu îl poate verifica în siguranță.", "Setora");
            return;
        }

        _mergeQueue.RemoveAll(item => SameSet(item.DestinationSet, target) && item.DestinationBankFile.Equals(targetBank, StringComparison.OrdinalIgnoreCase) && item.DestinationSlot == destinationSlot);
        _mergeQueue.Add(new MergeToneRequest(program, source, target, targetBank, destinationSlot));
        destination.AddQueued(program, destinationSlot, targetBank);
        _status.Text = $"Import complet în curs: {program.Name} → {targetBank}, poziția {destinationSlot}.";
        StartDroppedImport(destination, target);
    }

    private void StartDroppedImport(SetPane destination, KorgSet target)
    {
        if (destination.IsWorkingSet && Directory.Exists(target.Path) && _kbdMergeQueue.Count > 0)
        {
            _ = CommitKeyboardSetDropToWorkingSetAsync(destination, target);
            return;
        }
        if (destination.IsWorkingSet && Directory.Exists(target.Path) && _kbdMergeQueue.Count == 0)
        {
            _ = CommitDropToWorkingSetAsync(destination, target);
            return;
        }
        var parent = Path.GetDirectoryName(Path.GetFullPath(target.Path));
        if (string.IsNullOrWhiteSpace(parent))
        {
            MessageBox.Show(this, "Nu pot determina folderul în care să salvez SET-ul rezultat.", "Import nereușit", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        _ = SaveMergedSetAsync(parent, showCompletion: false);
    }

    private async Task CommitKeyboardSetDropToWorkingSetAsync(SetPane pane, KorgSet target)
    {
        _mergeBusy = true;
        using var loading = CreateLoadingDialog("SCRIU KBD SET-UL", "Adaug Upper 1, Upper 2, Upper 3 și Lower în SET-ul tău…");
        loading.Show(this);
        try
        {
            var requests = _kbdMergeQueue.ToArray();
            if (requests.Length == 0) throw new InvalidOperationException("Coada de import KBD SET este goală.");
            var updated = await Task.Run(() => KorgSetMerger.MergeKeyboardSetsIntoExistingSet(target, requests));
            ShowSet(pane, updated, "KBD SET", requests[^1].DestinationBankFile, requests[^1].DestinationSlot, showWarnings: false);
            pane.IsWorkingSet = true;
            _status.Text = $"Import complet: {requests.Length} KBD SET, cu cele patru părți și sunetele păstrate. SET-ul tău este actualizat.";
        }
        catch (Exception ex)
        {
            _kbdMergeQueue.Clear();
            _left.ClearQueued();
            _right.ClearQueued();
            _status.Text = "Importul KBD SET nu a fost finalizat.";
            MessageBox.Show(this, ex.Message, "Importul nu a fost finalizat", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally { loading.Close(); _mergeBusy = false; }
    }

    private async Task CommitDropToWorkingSetAsync(SetPane pane, KorgSet target)
    {
        _mergeBusy = true;
        using var loading = CreateLoadingDialog("SCRIU TONUL COMPLET", "Adaug sunetul și sample-urile necesare în SET-ul tău…");
        loading.Show(this);
        try
        {
            var requests = _mergeQueue.ToArray();
            var count = requests.Length;
            if (count == 0) throw new InvalidOperationException("Coada de import este goală.");
            var updated = await Task.Run(() => KorgSetMerger.MergeTonesIntoExistingSet(target, requests));
            ShowSet(pane, updated, "SOUND", requests[^1].DestinationBankFile, requests[^1].DestinationSlot, showWarnings: false);
            pane.IsWorkingSet = true;
            _status.Text = $"Import complet: {count} ton(uri), cu setările și sunetele lor. SET-ul tău este actualizat.";
        }
        catch (Exception ex)
        {
            _mergeQueue.Clear();
            _left.ClearQueued();
            _right.ClearQueued();
            _status.Text = "Importul tonului nu a fost finalizat.";
            MessageBox.Show(this, ex.Message, "Importul nu a fost finalizat", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally { loading.Close(); _mergeBusy = false; }
    }

    private void SaveMergedSet(SetPane pane)
    {
        if (_mergeBusy) return;
        if (_mergeQueue.Count == 0 && _kbdMergeQueue.Count == 0)
        {
            if (pane.LoadedSet is null) { MessageBox.Show(this, "Deschide sau creează un SET înainte de salvare.", "Setora"); return; }
            using var exportDialog = new FolderBrowserDialog { Description = "Alege folderul în care salvez SET-ul complet, cu toate tonurile și sample-urile." };
            if (exportDialog.ShowDialog(this) == DialogResult.OK)
                _ = ExportCompleteSetAsync(pane.LoadedSet, exportDialog.SelectedPath);
            return;
        }
        if (pane.LoadedSet is null || _mergeQueue.Any(item => !SameSet(item.DestinationSet, pane.LoadedSet))
            || _kbdMergeQueue.Any(item => !SameSet(item.DestinationSet, pane.LoadedSet)))
        {
            MessageBox.Show(this, "Salvează din panoul SET ales ca destinație.", "Setora");
            return;
        }
        using var dialog = new FolderBrowserDialog { Description = "Alege locația în care creez folderul complet al SET-ului nou. Originalele rămân intacte." };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        _ = SaveMergedSetAsync(dialog.SelectedPath);
    }

    private async Task ExportCompleteSetAsync(KorgSet set, string parentFolder)
    {
        _mergeBusy = true;
        using var loading = CreateLoadingDialog("SALVEZ SET-UL COMPLET", "Pregătesc băncile pentru PA4X și verific fișierele sample-urilor…");
        loading.Show(this);
        try
        {
            var output = await Task.Run(() => KorgSetMerger.ExportCompleteSet(set, parentFolder));
            _status.Text = "SET complet salvat: " + output;
            loading.Close();
            MessageBox.Show(this, "SET complet salvat în:\n" + output, "Setora", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception ex)
        {
            loading.Close();
            MessageBox.Show(this, ex.Message, "Salvarea nu a fost finalizată", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally { loading.Close(); _mergeBusy = false; }
    }

    private void CreateOwnSet(SetPane pane)
    {
        if (_mergeBusy) return;
        // Creating a fresh destination is normally done in the empty pane while
        // the source SET is open in the opposite pane. Use that SET as the
        // structural template in this case.
        var template = pane.LoadedSet ?? (ReferenceEquals(pane, _left) ? _right.LoadedSet : _left.LoadedSet);
        if (template is null)
        {
            MessageBox.Show(this, "Deschide un SET într-unul dintre panouri. Îl folosesc ca model și creez SET-ul nou în celălalt panou, cu băncile goale.", "Setora");
            return;
        }
        if (_mergeQueue.Count > 0 || _kbdMergeQueue.Count > 0)
        {
            MessageBox.Show(this, "Salvează merge-ul aflat în coadă înainte să creezi un SET nou.", "Setora");
            return;
        }
        var setName = AskForSetName(template.DisplayName + " - Set nou");
        if (setName is null) return;
        using var dialog = new FolderBrowserDialog { Description = "Alege folderul în care creez noul tău SET." };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        _ = CreateOwnSetAsync(pane, template, setName, dialog.SelectedPath);
    }

    private async Task CreateOwnSetAsync(SetPane pane, KorgSet template, string setName, string parentFolder)
    {
        _mergeBusy = true;
        using var loading = CreateLoadingDialog("CREEZ SET-UL GOL", "Pregătesc băncile goale și structura pentru PA4X…");
        loading.Show(this);
        try
        {
            _status.Text = "Creez SET-ul nou cu băncile SOUND goale…";
            var output = await Task.Run(() => KorgSetMerger.CreateNewSetFromTemplate(template, parentFolder, setName));
            var createdSet = await Task.Run(() => KorgSetReader.Load(output));
            ShowSet(pane, createdSet);
            pane.IsWorkingSet = true;
            _status.Text = $"SET-ul tău a fost creat: {output}";
            loading.Close();
            MessageBox.Show(this, $"SET nou creat:\n{output}\n\nBăncile SOUND sunt goale. Poți trage tonuri din celălalt panou în orice căsuță liberă și salva SET-ul complet.", "Setora", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception ex)
        {
            _status.Text = "SET-ul nou nu a fost creat.";
            loading.Close();
            MessageBox.Show(this, ex.Message, "Setora", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally { _mergeBusy = false; }
    }

    private static Form CreateLoadingDialog(string title, string message)
    {
        var dialog = new Form
        {
            Text = string.Empty,
            ClientSize = new Size(440, 150),
            StartPosition = FormStartPosition.CenterParent,
            FormBorderStyle = FormBorderStyle.None,
            ControlBox = false,
            ShowInTaskbar = false,
            BackColor = Deck,
            ForeColor = TextColor,
            Font = new Font("Tahoma", 9F, FontStyle.Bold),
            Padding = new Padding(18)
        };
        dialog.Paint += (_, e) =>
        {
            using var border = new Pen(Color.FromArgb(0, 115, 116), 2);
            e.Graphics.DrawRectangle(border, 1, 1, dialog.ClientSize.Width - 3, dialog.ClientSize.Height - 3);
        };
        var heading = new Label
        {
            Text = "SETORA  •  " + title,
            Dock = DockStyle.Top,
            Height = 30,
            TextAlign = ContentAlignment.MiddleCenter,
            ForeColor = Color.FromArgb(239, 135, 0),
            Font = new Font("Tahoma", 10F, FontStyle.Bold)
        };
        var label = new Label
        {
            Text = message,
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleCenter,
            ForeColor = TextColor,
            Font = new Font("Tahoma", 9F, FontStyle.Bold)
        };
        var progress = new ProgressBar
        {
            Style = ProgressBarStyle.Marquee,
            MarqueeAnimationSpeed = 22,
            Dock = DockStyle.Bottom,
            Height = 12,
            ForeColor = Color.FromArgb(0, 125, 126),
            Margin = new Padding(8)
        };
        dialog.Controls.Add(progress);
        dialog.Controls.Add(label);
        dialog.Controls.Add(heading);
        return dialog;
    }

    private string? AskForSetName(string initialName)
    {
        using var dialog = new Form
        {
            Text = "Numele noului SET",
            Width = 390,
            Height = 145,
            StartPosition = FormStartPosition.CenterParent,
            FormBorderStyle = FormBorderStyle.FixedDialog,
            MaximizeBox = false,
            MinimizeBox = false,
            BackColor = Deck,
            ForeColor = TextColor
        };
        var input = new TextBox { Text = initialName, Left = 14, Top = 14, Width = 344, Font = new Font("Tahoma", 9F) };
        var create = MakeButton("CREEAZĂ", Orange); create.DialogResult = DialogResult.OK; create.SetBounds(258, 52, 100, 34);
        var cancel = MakeButton("ANULEAZĂ", Tile); cancel.DialogResult = DialogResult.Cancel; cancel.SetBounds(150, 52, 100, 34);
        dialog.Controls.Add(input); dialog.Controls.Add(create); dialog.Controls.Add(cancel);
        dialog.AcceptButton = create; dialog.CancelButton = cancel;
        return dialog.ShowDialog(this) == DialogResult.OK && !string.IsNullOrWhiteSpace(input.Text)
            ? input.Text.Trim()
            : null;
    }

    private async Task SaveMergedSetAsync(string parentFolder, bool showCompletion = true)
    {
        _mergeBusy = true;
        using var loading = CreateLoadingDialog("SALVEZ SET-UL", "Verific și scriu tonurile și sample-urile în setul nou…");
        loading.Show(this);
        try
        {
            string output;
            int count;
            if (_kbdMergeQueue.Count > 0)
            {
                var requests = _kbdMergeQueue.ToArray();
                var destinationPane = _left.LoadedSet is { } leftSet && SameSet(requests[0].DestinationSet, leftSet) ? _left : _right;
                _status.Text = "Păstrez cele patru părți KBD SET și copiez sunetele și sample-urile folosite…";
                output = await Task.Run(() => KorgSetMerger.MergeKeyboardSetsToNewSet(requests[0].DestinationSet, requests, parentFolder));
                count = requests.Length;
                var savedSet = await Task.Run(() => KorgSetReader.Load(output));
                ShowSet(destinationPane, savedSet, "KBD SET", requests[^1].DestinationBankFile, requests[^1].DestinationSlot, showWarnings: false);
                destinationPane.IsWorkingSet = true;
            }
            else
            {
                var requests = _mergeQueue.ToArray();
                var destinationPane = _left.LoadedSet is { } leftSet && SameSet(requests[0].DestinationSet, leftSet) ? _left : _right;
                _status.Text = "Verific sample-urile, scriu și recitesc SET-ul nou…";
                output = await Task.Run(() => KorgSetMerger.MergeToNewSet(requests[0].DestinationSet, requests, parentFolder));
                count = requests.Length;
                var savedSet = await Task.Run(() => KorgSetReader.Load(output));
                ShowSet(destinationPane, savedSet, "SOUND", requests[^1].DestinationBankFile, requests[^1].DestinationSlot, showWarnings: false);
                destinationPane.IsWorkingSet = true;
            }
            _mergeQueue.Clear();
            _kbdMergeQueue.Clear();
            _left.ClearQueued();
            _right.ClearQueued();
            _status.Text = showCompletion
                ? $"SET nou creat: {output} — {count} element(e)."
                : $"Import complet: {count} element(e) cu setările și sunetele lor. SET-ul salvat: {output}";
            loading.Close();
            if (showCompletion)
                MessageBox.Show(this, $"SET nou creat:\n{output}\n\nSeturile originale nu au fost modificate.", "Setora", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception ex)
        {
            _status.Text = "Merge-ul nu a fost scris.";
            loading.Close();
            MessageBox.Show(this, ex.Message, "Merge-ul nu a fost scris", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally { _mergeBusy = false; }
    }

    private void GenerateReport(SetPane pane)
    {
        if (pane.LoadedSet is null) { MessageBox.Show(this, "Deschide un set înainte să generezi raportul.", "Setora"); return; }
        using var dialog = new SaveFileDialog { Title = "Salvează raportul", Filter = "Raport text (*.txt)|*.txt", FileName = $"{SafeFileName(pane.LoadedSet.DisplayName)}-Report.txt" };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        var report = new StringBuilder();
        report.AppendLine("SETORA — RAPORT SET PA4X");
        report.AppendLine($"Set: {pane.LoadedSet.DisplayName}");
        report.AppendLine($"Bănci SOUND: {pane.LoadedSet.SoundBanks.Count}");
        report.AppendLine();
        foreach (var bank in pane.LoadedSet.SoundBanks)
        {
            report.AppendLine($"[{bank.FileName}] ({bank.Programs.Count} tonuri)");
            foreach (var program in bank.Programs)
                report.AppendLine($"{program.Slot,3}  {program.Name}");
            report.AppendLine();
        }
        report.AppendLine($"Tonuri în coada de merge către acest SET: {_mergeQueue.Count(item => SameSet(item.DestinationSet, pane.LoadedSet))}");
        File.WriteAllText(dialog.FileName, report.ToString(), Encoding.UTF8);
        _status.Text = $"Raport salvat: {dialog.FileName}";
    }

    private void CopyFromOtherSet(SetPane destination)
    {
        var sourcePane = ReferenceEquals(destination, _left) ? _right : _left;
        if (sourcePane.SelectedProgram is not { } selected)
        {
            MessageBox.Show(this, "Selectează un ton din celălalt panou sau ține apăsat pe el și trage-l aici.", "Setora");
            return;
        }
        var targetSlot = destination.FindFirstEmptySlotOnPage();
        if (targetSlot is null)
        {
            MessageBox.Show(this, "Pagina nu are nicio căsuță liberă. Alege altă pagină sau trage peste un ton existent ca să-l înlocuiești.", "Setora");
            return;
        }
        QueueProgram(selected, destination, targetSlot.Value);
    }

    private void ToggleExpertMode(SetPane pane)
    {
        pane.ExpertMode = !pane.ExpertMode;
        var showAudioTools = _left.ExpertMode || _right.ExpertMode;
        _root.RowStyles[1].Height = showAudioTools ? 48 : 0;
        _root.RowStyles[2].Height = showAudioTools ? 43 : 38;
        _midiPanel.Visible = showAudioTools;
        _statusPanel.Visible = true;
        pane.RefreshToneGrid();
        if (pane.ExpertMode && pane.SelectedProgram is { } p)
            _status.Text = $"Expert: {p.BankFile}, slot {p.Slot}, record {p.SoundRecord?.CompressedRecord.Length ?? 0} B, decomprimat {p.SoundRecord?.DecompressedParameters.Length ?? 0} B, XOR {p.SoundRecord?.Checksum ?? 0}.";
        else _status.Text = pane.ExpertMode ? "Expert Mode activ — detaliile sloturilor sunt afișate pe tonuri." : "Expert Mode dezactivat.";
    }

    private void SelectProgram(ProgramEntry program, SetPane pane)
    {
        _selectedProgram = program;
        _selectedPane = pane;
        pane.SelectedProgram = program;
        if (_midiDevices.SelectedIndex < 0)
        {
            _midiStatus.Text = $"Selectat: {program.Name} — conectează PA4X prin USB MIDI și apasă ⟳.";
            return;
        }
        if (_midiPreview.SelectSound(program))
            _midiStatus.Text = $"MIDI: {program.Name}. Pe PA4X trebuie să fie încărcat setul sursă.";
        else
            _midiStatus.Text = $"Ton selectat: {program.Name}; banca MIDI nu poate fi dedusă din {program.BankFile}.";
    }

    private void PlayMidiNote(int note)
    {
        if (_selectedProgram is null) { _midiStatus.Text = "Selectează un ton înainte să apeși clapele MIDI."; return; }
        try { _midiPreview.NoteOn(note); }
        catch (Exception ex) { _midiStatus.Text = ex.Message; }
    }

    private void StopMidiNote(int note)
    {
        try { _midiPreview.NoteOff(note); }
        catch (Exception ex) { _midiStatus.Text = ex.Message; }
    }

    private void RefreshMidiDevices()
    {
        var oldIndex = _midiDevices.SelectedIndex;
        _midiDevices.Items.Clear();
        var names = MidiPreview.GetOutputNames();
        for (var i = 0; i < names.Count; i++) _midiDevices.Items.Add(new MidiDeviceChoice((uint)i, names[i]));
        _midiDevices.DisplayMember = nameof(MidiDeviceChoice.Name);
        if (_midiDevices.Items.Count > 0) _midiDevices.SelectedIndex = Math.Clamp(oldIndex, 0, _midiDevices.Items.Count - 1);
        else _midiStatus.Text = "Nu s-a găsit MIDI OUT. Conectează PA4X și apasă ⟳.";
    }

    private void MidiDeviceSelectionChanged(object? sender, EventArgs e)
    {
        if (_midiDevices.SelectedItem is not MidiDeviceChoice device) return;
        try
        {
            _midiPreview.Open(device.Index);
            _midiPreview.SetChannel(Math.Max(1, _midiChannels.SelectedIndex + 1));
            _midiStatus.Text = $"MIDI OUT: {device.Name}. Selectează un ton; setul trebuie încărcat pe PA4X.";
            if (_selectedProgram is not null && _selectedPane is not null) SelectProgram(_selectedProgram, _selectedPane);
        }
        catch (Exception ex) { _midiStatus.Text = ex.Message; }
    }

    private KorgSet? FindLoadedSet(ProgramEntry program)
    {
        bool Contains(KorgSet set) => set.SoundBanks.Concat(set.StyleBanks ?? Array.Empty<SoundBank>())
            .Concat(set.KeyboardSetBanks ?? Array.Empty<SoundBank>())
            .Concat(set.PadBanks ?? Array.Empty<SoundBank>())
            .Any(bank => bank.Programs.Any(candidate => ReferenceEquals(candidate, program)));

        if (_left.LoadedSet is { } left && Contains(left)) return left;
        if (_right.LoadedSet is { } right && Contains(right)) return right;
        return FindLoadedSet(program.SetPath);
    }

    private KorgSet? FindLoadedSet(string path) =>
        _left.LoadedSet is { } left && SamePath(left.Path, path) ? left
        : _right.LoadedSet is { } right && SamePath(right.Path, path) ? right
        : null;

    private static bool SamePath(string left, string right) =>
        Path.GetFullPath(left).Equals(Path.GetFullPath(right), StringComparison.OrdinalIgnoreCase);

    private static bool SameSet(KorgSet left, KorgSet right) =>
        SamePath(left.Path, right.Path) && left.RootPrefix.Equals(right.RootPrefix, StringComparison.OrdinalIgnoreCase);

    private static string SafeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars().ToHashSet();
        var safe = new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim(' ', '.');
        return string.IsNullOrWhiteSpace(safe) ? "Setora" : safe;
    }

    private sealed record MidiDeviceChoice(uint Index, string Name);

    private static Button MakeButton(string text, Color color) => new()
    {
        Text = text,
        FlatStyle = FlatStyle.Flat,
        BackColor = color,
        ForeColor = TextColor,
        Font = new Font("Tahoma", 9F, FontStyle.Bold),
        Cursor = Cursors.Hand,
        Height = 34,
        Margin = new Padding(2),
        UseVisualStyleBackColor = false
    };

    private sealed class SetPane : Panel
    {
        private readonly Action<SetPane> _open;
        private readonly Action<ProgramEntry, SetPane, int> _queue;
        private readonly Action<ProgramEntry, SetPane> _select;
        private readonly Action<SetPane> _save;
        private readonly Action<SetPane> _create;
        private readonly Action<SetPane> _report;
        private readonly Action<SetPane> _copy;
        private readonly Action<SetPane> _expert;
        private readonly Button[] _tiles = new Button[8];
        private readonly int[] _tileTargetSlots = new int[8];
        private readonly TableLayoutPanel _tabs;
        private readonly TableLayoutPanel _toneGrid;
        private readonly Button[] _pages = new Button[6];
        private readonly List<Button> _bankButtons = new();
        private readonly List<Button> _leftFavorites = new();
        private readonly List<Button> _rightFavorites = new();
        private readonly FlowLayoutPanel _leftFavoriteRail;
        private readonly FlowLayoutPanel _bankRail;
        private readonly Panel _tileHost;
        private readonly Label _emptyInfo;
        private readonly Label _setName;
        private readonly Label _headCategory;
        private readonly Button _reportButton;
        private readonly TextBox _search;
        private readonly Button _userPicker;
        private readonly Button _expertButton;
        private readonly Label _queueHint;
        private SoundBank? _bank;
        private int _page;
        private readonly Dictionary<string, string> _customBankNames = new(StringComparer.OrdinalIgnoreCase);
        private Point _dragStart;
        private ProgramEntry? _dragCandidate;
        private string _category = "SOUND";
        private readonly List<List<QueuedProgram>> _queuedByPage = Enumerable.Range(0, 6).Select(_ => new List<QueuedProgram>()).ToList();
        private static readonly Dictionary<string, ProgramEntry> DragPrograms = new(StringComparer.Ordinal);
        private sealed record QueuedProgram(ProgramEntry Program, int Slot, string BankFile);

        private sealed class DragGhost : Form
        {
            private bool _pulse;
            public DragGhost(string name)
            {
                FormBorderStyle = FormBorderStyle.None;
                ShowInTaskbar = false;
                StartPosition = FormStartPosition.Manual;
                ClientSize = new Size(190, 58);
                BackColor = Color.FromArgb(34, 37, 38);
                Opacity = 0.94;
                Controls.Add(new Label { Dock = DockStyle.Fill, Text = "↗  " + name + "\n     Mută complet", TextAlign = ContentAlignment.MiddleLeft, ForeColor = TextColor, Font = new Font("Tahoma", 8.5F, FontStyle.Bold), Padding = new Padding(12, 4, 4, 4) });
                DoubleBuffered = true;
            }
            protected override bool ShowWithoutActivation => true;
            protected override CreateParams CreateParams
            {
                get { var cp = base.CreateParams; cp.ExStyle |= 0x00000020 | 0x08000000 | 0x00000080; return cp; }
            }
            protected override void WndProc(ref Message m)
            {
                if (m.Msg == 0x0084) { m.Result = (IntPtr)(-1); return; }
                base.WndProc(ref m);
            }
            protected override void OnPaint(PaintEventArgs e)
            {
                base.OnPaint(e);
                using var pen = new Pen(_pulse ? Color.FromArgb(239, 135, 0) : Color.FromArgb(0, 142, 143), 2);
                e.Graphics.DrawRectangle(pen, 1, 1, ClientSize.Width - 3, ClientSize.Height - 3);
            }
            public void Animate(Point cursor)
            {
                Location = new Point(cursor.X + 18, cursor.Y + 20);
                _pulse = !_pulse;
                Invalidate();
            }
        }

        public SetPane(string side, Action<SetPane> open, Action<ProgramEntry, SetPane, int> queue,
            Action<ProgramEntry, SetPane> select, Action<SetPane> save, Action<SetPane> create, Action<SetPane> report,
            Action<SetPane> copy, Action<SetPane> expert)
        {
            _open = open; _queue = queue; _select = select; _save = save; _create = create; _report = report; _copy = copy; _expert = expert;
            Dock = DockStyle.Fill;
            BackColor = Deck;
            Margin = new Padding(2);
            Padding = new Padding(1);
            AllowDrop = true;

            var outer = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, BackColor = Deck };
            outer.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            outer.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 112));
            Controls.Add(outer);

            var main = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 6, BackColor = Deck };
            main.RowStyles.Add(new RowStyle(SizeType.Absolute, 43));
            main.RowStyles.Add(new RowStyle(SizeType.Absolute, 29));
            main.RowStyles.Add(new RowStyle(SizeType.Absolute, 39));
            main.RowStyles.Add(new RowStyle(SizeType.Absolute, 32));
            main.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            main.RowStyles.Add(new RowStyle(SizeType.Absolute, 40));
            outer.Controls.Add(main, 0, 0);

            _tabs = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 4, RowCount = 1, BackColor = Dark, Margin = new Padding(0) };
            for (var i = 0; i < 4; i++) _tabs.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 25));
            foreach (var category in new[] { "STYLE", "KBD SET", "PAD", "SOUND" })
            {
                var button = MakeHeaderButton(category);
                SetHeaderSelected(button, category == "SOUND");
                button.Click += (_, _) => SetCategory(category);
                _tabs.Controls.Add(button);
            }
            main.Controls.Add(_tabs, 0, 0);

            var head = new Panel { Dock = DockStyle.Fill, BackColor = Deck, Padding = new Padding(5, 0, 4, 0) };
            _headCategory = new Label { Text = "SOUND SELECT:", AutoSize = true, ForeColor = Color.FromArgb(220, 220, 220), Location = new Point(2, 6), Font = new Font("Tahoma", 8.5F, FontStyle.Bold) };
            _setName = new Label { Text = $"SET {side} — DESCHIDE UN SET", ForeColor = Color.FromArgb(232, 132, 0), TextAlign = ContentAlignment.MiddleRight, AutoEllipsis = true, Anchor = AnchorStyles.Top | AnchorStyles.Right, Font = new Font("Tahoma", 8.5F, FontStyle.Bold) };
            _setName.Cursor = Cursors.Hand;
            _setName.Click += (_, _) => _open(this);
            head.Resize += (_, _) => { _setName.Left = _headCategory.Right + 4; _setName.Top = 0; _setName.Height = 23; _setName.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right; _setName.Width = Math.Max(80, head.Width - _setName.Left - 3); };
            head.Controls.Add(_headCategory); head.Controls.Add(_setName);
            main.Controls.Add(head, 0, 1);

            var pickers = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 1, Padding = new Padding(4, 2, 4, 2), BackColor = Deck };
            pickers.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            _userPicker = MakeButton("User", Tile);
            _userPicker.Dock = DockStyle.Fill;
            _userPicker.Margin = new Padding(1, 4, 1, 4);
            _userPicker.Font = new Font("Tahoma", 8.5F, FontStyle.Bold);
            _userPicker.FlatAppearance.BorderColor = Dark;
            _userPicker.FlatAppearance.BorderSize = 1;
            _userPicker.FlatAppearance.MouseOverBackColor = Color.FromArgb(73, 75, 76);
            _userPicker.ForeColor = Color.FromArgb(239, 135, 0);
            pickers.Controls.Add(_userPicker, 0, 0);
            main.Controls.Add(pickers, 0, 2);

            var searchRow = new Panel { Dock = DockStyle.Fill, BackColor = Deck, Padding = new Padding(6, 2, 6, 2) };
            var searchLabel = new Label { Text = "PROGRAM SELECT:", ForeColor = Color.Silver, AutoSize = true, Location = new Point(2, 7), Font = new Font("Tahoma", 8F, FontStyle.Bold) };
            _search = new TextBox { PlaceholderText = "Search...   ⚲", BackColor = Color.FromArgb(29, 31, 32), ForeColor = TextColor, BorderStyle = BorderStyle.FixedSingle, Font = new Font("Tahoma", 8.5F), Anchor = AnchorStyles.Top | AnchorStyles.Right, Width = 128, Top = 2 };
            _search.TextChanged += (_, _) => RefreshToneGrid();
            searchRow.Controls.Add(searchLabel); searchRow.Controls.Add(_search);
            searchRow.Resize += (_, _) => _search.Left = searchRow.Width - _search.Width - 2;
            main.Controls.Add(searchRow, 0, 3);

            var browser = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, RowCount = 1, Padding = new Padding(3), BackColor = Deck };
            browser.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 64));
            browser.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            browser.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 64));
            var leftRail = new FlowLayoutPanel { Dock = DockStyle.Fill, BackColor = Deck, FlowDirection = FlowDirection.TopDown, WrapContents = false, Margin = new Padding(0), Padding = new Padding(0), AutoScroll = true };
            _leftFavoriteRail = leftRail;
            leftRail.HandleCreated += (_, _) => SetWindowTheme(leftRail.Handle, "DarkMode_Explorer", null);
            browser.Controls.Add(leftRail, 0, 0);

            _tileHost = new Panel { Dock = DockStyle.Fill, BackColor = Deck, Margin = new Padding(1) };
            _toneGrid = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 4, BackColor = Deck, Padding = new Padding(1) };
            _toneGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50)); _toneGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            for (var row = 0; row < 4; row++) _toneGrid.RowStyles.Add(new RowStyle(SizeType.Percent, 25));
            for (var i = 0; i < _tiles.Length; i++)
            {
                var tile = new Button { Dock = DockStyle.Fill, Margin = new Padding(2), FlatStyle = FlatStyle.Flat, BackColor = Tile, ForeColor = TextColor, TextAlign = ContentAlignment.MiddleCenter, Font = new Font("Tahoma", 8.5F, FontStyle.Bold), UseVisualStyleBackColor = false, AllowDrop = true, Tag = i, Cursor = Cursors.Hand };
                tile.FlatAppearance.BorderColor = Dark; tile.FlatAppearance.BorderSize = 1; tile.FlatAppearance.MouseOverBackColor = Color.FromArgb(73, 75, 76);
                tile.Click += TileClicked;
                tile.MouseDown += TileMouseDown;
                tile.MouseMove += TileMouseMove;
                tile.DragEnter += TileDragEnter;
                tile.DragOver += TileDragEnter;
                tile.DragLeave += TileDragLeave;
                tile.DragDrop += TileDragDrop;
                tile.Paint += TilePaint;
                _tiles[i] = tile;
            }
            _emptyInfo = new Label { Dock = DockStyle.Fill, BackColor = Deck, ForeColor = Color.FromArgb(175, 175, 175), Font = new Font("Tahoma", 9F, FontStyle.Bold), TextAlign = ContentAlignment.MiddleCenter, Visible = false };
            _queueHint = new Label { Dock = DockStyle.Bottom, Height = 20, BackColor = Color.FromArgb(25, 27, 28), ForeColor = Color.FromArgb(255, 190, 90), TextAlign = ContentAlignment.MiddleLeft, AutoEllipsis = true, Font = new Font("Tahoma", 8F, FontStyle.Bold) };
            _tileHost.Controls.Add(_toneGrid); _tileHost.Controls.Add(_emptyInfo); _tileHost.Controls.Add(_queueHint);
            browser.Controls.Add(_tileHost, 1, 0);

            _bankRail = new FlowLayoutPanel { Dock = DockStyle.Fill, BackColor = Deck, FlowDirection = FlowDirection.TopDown, WrapContents = false, Margin = new Padding(0), Padding = new Padding(0), AutoScroll = true };
            _bankRail.HandleCreated += (_, _) => SetWindowTheme(_bankRail.Handle, "DarkMode_Explorer", null);
            browser.Controls.Add(_bankRail, 2, 0);
            main.Controls.Add(browser, 0, 4);

            var pageBar = new FlowLayoutPanel { Dock = DockStyle.Fill, BackColor = Color.FromArgb(25, 27, 28), FlowDirection = FlowDirection.LeftToRight, WrapContents = false, Padding = new Padding(4, 2, 2, 0), Margin = new Padding(0) };
            for (var i = 0; i < _pages.Length; i++)
            {
                var pageIndex = i;
                var pageButton = new Button { Text = "P" + (i + 1), Size = new Size(44, 36), Margin = new Padding(1, 0, 1, 0), BackColor = Color.FromArgb(48, 50, 51), ForeColor = TextColor, FlatStyle = FlatStyle.Flat, Font = new Font("Tahoma", 8.5F, FontStyle.Bold), UseVisualStyleBackColor = false, Cursor = Cursors.Hand, Tag = i };
                pageButton.FlatAppearance.BorderColor = Dark; pageButton.FlatAppearance.BorderSize = 1;
                pageButton.Paint += PagePaint;
                pageButton.Click += (_, _) => SelectPage(pageIndex);
                _pages[i] = pageButton;
                pageBar.Controls.Add(pageButton);
            }
            var model = new Label { Text = "PA4X V3", ForeColor = Color.FromArgb(115, 115, 115), AutoSize = true, Margin = new Padding(8, 8, 2, 0), Font = new Font("Tahoma", 7.5F) };
            pageBar.Controls.Add(model);
            main.Controls.Add(pageBar, 0, 5);

            var actions = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 5, BackColor = Color.FromArgb(26, 28, 29), Padding = new Padding(6), Margin = new Padding(0) };
            actions.RowStyles.Add(new RowStyle(SizeType.Absolute, 47));
            actions.RowStyles.Add(new RowStyle(SizeType.Absolute, 47));
            actions.RowStyles.Add(new RowStyle(SizeType.Absolute, 61));
            actions.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            actions.RowStyles.Add(new RowStyle(SizeType.Absolute, 50));
            var saveButton = MakeActionButton("Save"); saveButton.Click += (_, _) => _save(this); actions.Controls.Add(saveButton, 0, 0);
            var createSetButton = MakeActionButton("Creează SET nou"); createSetButton.Click += (_, _) => _create(this); actions.Controls.Add(createSetButton, 0, 1);
            _reportButton = MakeActionButton("Generate Report\n" + _category); _reportButton.Click += (_, _) => _report(this); actions.Controls.Add(_reportButton, 0, 2);
            var copyHost = new Panel { Dock = DockStyle.Fill, BackColor = Color.FromArgb(26, 28, 29) };
            var copyButton = MakeActionButton("Copy from\nanother SET"); copyButton.Dock = DockStyle.None; copyButton.Size = new Size(96, 76); copyButton.Margin = Padding.Empty; copyButton.TextAlign = ContentAlignment.MiddleCenter; copyButton.Padding = new Padding(3);
            copyButton.Click += (_, _) => _copy(this);
            copyHost.Controls.Add(copyButton);
            copyHost.Resize += (_, _) => copyButton.Location = new Point(Math.Max(0, (copyHost.ClientSize.Width - copyButton.Width) / 2), Math.Max(0, (copyHost.ClientSize.Height - copyButton.Height) / 2));
            actions.Controls.Add(copyHost, 0, 3);
            _expertButton = MakeActionButton("☷  EXPERT Mode"); _expertButton.BackColor = Accent; _expertButton.Click += (_, _) => _expert(this); actions.Controls.Add(_expertButton, 0, 4);
            outer.Controls.Add(actions, 1, 0);

            RefreshToneGrid();
        }

        public KorgSet? LoadedSet { get; private set; }
        public bool IsWorkingSet { get; set; }
        public string? SelectedBankFile => _bank?.FileName;
        public string SelectedCategory => _category;
        public int SelectedPage => _page;
        public ProgramEntry? SelectedProgram { get; set; }
        public bool ExpertMode { get; set; }

        public void ShowSet(KorgSet set, string? category = null, string? bankFile = null, int? slot = null)
        {
            LoadedSet = set;
            _customBankNames.Clear();
            if (Directory.Exists(set.Path))
            {
                try
                {
                    var namesFile = Path.Combine(set.Path, "SETORA-BANKNAMES.json");
                    if (File.Exists(namesFile))
                        foreach (var pair in JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(namesFile)) ?? new())
                            _customBankNames[pair.Key] = pair.Value;
                }
                catch { _customBankNames.Clear(); }
            }
            _setName.Text = set.DisplayName;
            _category = category ?? "SOUND";
            _page = slot is > 0 ? Math.Clamp((slot.Value - 1) / 8, 0, 5) : 0;
            var banks = GetCategoryBanks();
            _bank = banks.FirstOrDefault(bank => bank.FileName.Equals(bankFile, StringComparison.OrdinalIgnoreCase)) ?? banks.FirstOrDefault();
            SelectedProgram = null;
            ClearQueued();
            _userPicker.ForeColor = Color.FromArgb(239, 135, 0);
            foreach (Control control in _tabs.Controls)
                if (control is Button tab) SetHeaderSelected(tab, tab.Text == _category);
            _reportButton.Text = "Generate Report\n" + _category;
            RefreshBankRail();
            RefreshToneGrid();
        }

        public void AddQueued(ProgramEntry program, int slot, string bankFile)
        {
            if (slot < 1 || slot > _pages.Length * 8)
            {
                _queueHint.Text = "Poziția aleasă nu este disponibilă în această vizualizare.";
                _queueHint.ForeColor = Color.FromArgb(240, 145, 40);
                InvalidatePages();
                return;
            }
            var page = (slot - 1) / 8;
            _queuedByPage[page].RemoveAll(item => item.Slot == slot && item.BankFile.Equals(bankFile, StringComparison.OrdinalIgnoreCase));
            _queuedByPage[page].Add(new QueuedProgram(program, slot, bankFile));
            RefreshToneGrid();
        }

        public int? FindFirstEmptySlotOnPage()
        {
            if (_bank is null) return null;
            var start = _page * 8 + 1;
            for (var slot = start; slot < start + 8; slot++)
                if (!_bank.Programs.Any(program => program.Slot == slot)
                    && !_queuedByPage[_page].Any(item => item.Slot == slot && item.BankFile.Equals(_bank.FileName, StringComparison.OrdinalIgnoreCase))) return slot;
            return null;
        }

        public void ClearQueued()
        {
            foreach (var page in _queuedByPage) page.Clear();
            _queueHint.Text = string.Empty;
            RefreshToneGrid();
        }

        public void RefreshToneGrid()
        {
            if (_category == "KBD SET" && _page > 5) _page = 5;
            for (var index = 0; index < _pages.Length; index++)
                _pages[index].Visible = true;
            RefreshSearchPage();
            _headCategory.Text = _category + " SELECT:";
            var all = _bank?.Programs ?? Array.Empty<ProgramEntry>();
            var query = _search.Text.Trim();
            var results = query.Length == 0 ? all : all.Where(p => p.Name.Contains(query, StringComparison.OrdinalIgnoreCase)).ToArray();
            var visible = new (ProgramEntry? Program, bool Queued)[8];
            var pageStart = _page * 8 + 1;
            for (var i = 0; i < 8; i++)
            {
                var program = results.FirstOrDefault(item => item.Slot == pageStart + i);
                if (program is not null) visible[i] = (program, false);
            }
            foreach (var queued in _queuedByPage[_page].Where(item => _bank is not null && item.BankFile.Equals(_bank.FileName, StringComparison.OrdinalIgnoreCase)))
            {
                var queuedIndex = queued.Slot - pageStart;
                if (queuedIndex is >= 0 and < 8) visible[queuedIndex] = (queued.Program, true);
            }

            var info = _bank is null
                ? $"Nu există bănci User pentru categoria {_category} în acest SET."
                : string.Empty;
            _emptyInfo.Visible = info.Length > 0;
            _emptyInfo.Text = info;
            _toneGrid.SuspendLayout();
            _toneGrid.Controls.Clear();
            _toneGrid.Visible = _bank is not null;
            for (var i = 0; i < _tiles.Length; i++)
            {
                var tile = _tiles[i];
                _tileTargetSlots[i] = pageStart + i;
                tile.Enabled = _category != "KBD SET" || _tileTargetSlots[i] <= 48;
                var item = visible[i];
                if (item.Program is not null)
                {
                    tile.Tag = item.Program;
                    tile.ContextMenuStrip?.Dispose();
                    tile.ContextMenuStrip = !item.Queued && _category == "KBD SET" && item.Program.KbdSetRecord is not null
                        ? CreateKbdToneMenu(item.Program)
                        : null;
                    var bankTag = _category switch
                    {
                        "STYLE" => "STYLE",
                        "KBD SET" => "KBD SET",
                        "PAD" => "PAD",
                        _ => _bank?.IsDrumKit == true ? "DK" : "PA800"
                    };
                    tile.Text = item.Program.Name + (ExpertMode ? $"\n{item.Program.BankFile}  #{item.Program.Slot}" : string.Empty);
                    tile.ForeColor = item.Queued ? Color.FromArgb(255, 193, 101) : TextColor;
                    tile.BackColor = item.Queued ? Color.FromArgb(69, 58, 42) : Tile;
                    tile.AccessibleDescription = $"{bankTag}  {item.Program.Slot}";
                    tile.Visible = true;
                    _toneGrid.Controls.Add(tile, i % 2, i / 2);
                    tile.Invalidate();
                }
                else
                {
                    tile.ContextMenuStrip?.Dispose();
                    tile.ContextMenuStrip = null;
                    tile.Visible = true; tile.Tag = null; tile.Text = string.Empty; tile.ForeColor = TextColor; tile.BackColor = Color.FromArgb(43, 45, 46); tile.AccessibleDescription = "Poziție liberă — poți plasa aici un ton";
                    _toneGrid.Controls.Add(tile, i % 2, i / 2);
                }
            }
            _toneGrid.ResumeLayout(true);
            var bankQueue = _queuedByPage[_page].Where(item => _bank is not null && item.BankFile.Equals(_bank.FileName, StringComparison.OrdinalIgnoreCase)).ToArray();
            _queueHint.Text = bankQueue.Length > 0
                ? "ÎN COADĂ: " + string.Join(" · ", bankQueue.Select(item => item.Program.Name + " → " + item.Slot).Take(2)) + (bankQueue.Length > 2 ? " …" : string.Empty)
                : string.Empty;
            UpdateBankButtonColors();
            foreach (var favorite in _leftFavorites.Concat(_rightFavorites))
                favorite.ForeColor = TextColor;
            InvalidatePages();
        }

        private ContextMenuStrip CreateKbdToneMenu(ProgramEntry program)
        {
            var menu = new ContextMenuStrip();
            menu.Items.Add("Redenumește tonul…", null, (_, _) => RenameKbdTone(program));
            menu.Items.Add("Șterge tonul", null, (_, _) => DeleteKbdTone(program));
            return menu;
        }

        private void RenameKbdTone(ProgramEntry program)
        {
            if (LoadedSet is null || !Directory.Exists(LoadedSet.Path))
            {
                MessageBox.Show(FindForm(), "Redenumirea este disponibilă pentru seturile salvate ca folder.", "Setora", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            using var dialog = new Form
            {
                Text = "Numele tonului KBD SET",
                ClientSize = new Size(380, 126),
                StartPosition = FormStartPosition.CenterParent,
                FormBorderStyle = FormBorderStyle.FixedDialog,
                MaximizeBox = false,
                MinimizeBox = false,
                BackColor = Deck,
                ForeColor = TextColor
            };
            var input = new TextBox { Text = program.Name, Left = 14, Top = 16, Width = 350, Font = new Font("Tahoma", 9F) };
            var save = new Button { Text = "SALVEAZĂ", DialogResult = DialogResult.OK, Left = 264, Top = 64, Width = 100, Height = 34, BackColor = Orange, ForeColor = TextColor, FlatStyle = FlatStyle.Flat };
            dialog.Controls.Add(input); dialog.Controls.Add(save); dialog.AcceptButton = save;
            if (dialog.ShowDialog(FindForm()) != DialogResult.OK || string.IsNullOrWhiteSpace(input.Text)) return;
            UpdateKbdTone(program, bytes => KorfKeyboardSetWriter.RenameSlot(bytes, program.Slot, input.Text.Trim(), program.BankFile));
        }

        private void DeleteKbdTone(ProgramEntry program)
        {
            if (MessageBox.Show(FindForm(), $"Ștergi tonul «{program.Name}» din banca {Path.GetFileNameWithoutExtension(program.BankFile)}?", "Șterge tonul", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
                return;
            UpdateKbdTone(program, bytes => KorfKeyboardSetWriter.ClearSlot(bytes, program.Slot, program.BankFile), clearSearch: true);
        }

        private void UpdateKbdTone(ProgramEntry program, Func<byte[], byte[]> update, bool clearSearch = false)
        {
            if (LoadedSet is null || !Directory.Exists(LoadedSet.Path)) return;
            try
            {
                var bankPath = Path.Combine(LoadedSet.Path, "KEYBOARDSET", program.BankFile);
                var replacement = update(File.ReadAllBytes(bankPath));
                var temporary = bankPath + ".setora.tmp";
                File.WriteAllBytes(temporary, replacement);
                File.SetAttributes(bankPath, FileAttributes.Normal);
                File.Move(temporary, bankPath, true);
                // Refresh only the data model and tile grid. Rebuilding the
                // whole pane here reset its visible state and could leave the
                // page looking empty after its last matching search result
                // was deleted.
                var refreshedSet = KorgSetReader.RefreshBanks(LoadedSet, "KEYBOARDSET", new[] { program.BankFile });
                LoadedSet = refreshedSet;
                _bank = GetCategoryBanks().FirstOrDefault(bank =>
                    bank.FileName.Equals(program.BankFile, StringComparison.OrdinalIgnoreCase));
                if (_bank is null)
                    throw new InvalidDataException($"Banca {program.BankFile} nu mai este disponibilă după actualizare.");
                SelectedProgram = null;
                if (clearSearch) _search.Clear();
                RefreshToneGrid();
                _queueHint.Text = "Setul a fost actualizat.";
            }
            catch (Exception ex)
            {
                MessageBox.Show(FindForm(), ex.Message, "Nu am putut modifica tonul", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        private void SetCategory(string category)
        {
            _category = category;
            _reportButton.Text = "Generate Report\n" + category;
            foreach (Control control in _tabs.Controls)
                if (control is Button button) SetHeaderSelected(button, button.Text == category);
            _page = 0;
            _bank = GetCategoryBanks().FirstOrDefault();
            _search.Clear();
            RefreshBankRail();
            RefreshToneGrid();
        }

        private IReadOnlyList<SoundBank> GetCategoryBanks() => _category switch
        {
            "STYLE" => LoadedSet?.StyleBanks?.Where(bank => Path.GetFileNameWithoutExtension(bank.FileName).StartsWith("USER", StringComparison.OrdinalIgnoreCase)).ToArray() ?? Array.Empty<SoundBank>(),
            "KBD SET" => LoadedSet?.KeyboardSetBanks ?? Array.Empty<SoundBank>(),
            "PAD" => LoadedSet?.PadBanks ?? Array.Empty<SoundBank>(),
            _ => LoadedSet?.SoundBanks ?? Array.Empty<SoundBank>()
        };

        private void SelectFavorite(string fileName)
        {
            _category = "STYLE";
            _reportButton.Text = "Generate Report\nSTYLE";
            foreach (Control control in _tabs.Controls)
                if (control is Button button) SetHeaderSelected(button, button.Text == "STYLE");
            _bank = LoadedSet?.StyleBanks?.FirstOrDefault(bank => Path.GetFileName(bank.FileName).Equals(fileName, StringComparison.OrdinalIgnoreCase));
            _page = 0;
            _search.Clear();
            RefreshBankRail();
            RefreshToneGrid();
        }

        private void RefreshBankRail()
        {
            RefreshFavoriteRails();
            UpdateBankButtonColors();
        }

        private void RefreshFavoriteRails()
        {
            var existingSideButtons = _leftFavorites.Concat(_rightFavorites).ToHashSet();
            foreach (var button in _leftFavorites.Concat(_rightFavorites)) button.Dispose();
            _leftFavorites.Clear();
            _rightFavorites.Clear();
            _leftFavoriteRail.Controls.Clear();
            foreach (var button in _bankRail.Controls.OfType<Button>().Where(button => !existingSideButtons.Contains(button)).ToArray()) button.Dispose();
            _bankRail.Controls.Clear();
            _bankButtons.Clear();

            var banks = GetCategoryBanks();
            if (_category == "KBD SET")
            {
                var leftCount = (banks.Count + 1) / 2;
                for (var i = 0; i < banks.Count; i++)
                {
                    var bankIndex = i;
                    var button = MakeSideButton(GetBankRailName(banks[i], i + 1), fitFullName: true);
                    button.Tag = bankIndex;
                    AddRenameMenu(button, banks[i].FileName);
                    button.Click += (_, _) => SelectBankGroupItem(bankIndex);
                    _bankButtons.Add(button);
                    if (i < leftCount)
                    {
                        _leftFavorites.Add(button);
                        _leftFavoriteRail.Controls.Add(button);
                    }
                    else
                    {
                        _rightFavorites.Add(button);
                        _bankRail.Controls.Add(button);
                    }
                }
            }
            else
            {
                for (var i = 0; i < banks.Count; i++)
                {
                    var bankIndex = i;
                    var button = MakeSideButton(GetBankRailName(banks[i], i + 1), fitFullName: true);
                    button.Tag = bankIndex;
                    AddRenameMenu(button, banks[i].FileName);
                    button.Click += (_, _) => SelectBankGroupItem(bankIndex);
                    _bankButtons.Add(button);
                    _bankRail.Controls.Add(button);
                }

                var favorites = LoadedSet?.FavoriteBanks ?? Array.Empty<string>();
                for (var i = 0; i < favorites.Count; i++)
                {
                    var favoriteNumber = int.Parse(favorites[i].AsSpan("FAVORITE".Length));
                    var button = MakeSideButton($"Favorite\n{favoriteNumber}");
                    button.Tag = favorites[i];
                    AddRenameMenu(button, favorites[i] + ".STY");
                    var favoriteFile = favorites[i] + ".STY";
                    button.Click += (_, _) => SelectFavorite(favoriteFile);
                    if (i < 7)
                    {
                        _leftFavorites.Add(button);
                        _leftFavoriteRail.Controls.Add(button);
                    }
                    else
                    {
                        _rightFavorites.Add(button);
                        _bankRail.Controls.Add(button);
                    }
                }
            }
        }

        private string GetBankRailName(SoundBank bank, int ordinal)
        {
            if (_customBankNames.TryGetValue(bank.FileName, out var customName) && !string.IsNullOrWhiteSpace(customName))
                return customName;
            var fileName = Path.GetFileNameWithoutExtension(bank.FileName);
            var digits = fileName.StartsWith("USER", StringComparison.OrdinalIgnoreCase) ? fileName.AsSpan(4) : ReadOnlySpan<char>.Empty;
            if (int.TryParse(digits, out var bankNumber) && bankNumber > 0)
            {
                var names = _category switch
                {
                    "KBD SET" => LoadedSet?.KeyboardSetBankNames,
                    "STYLE" => LoadedSet?.StyleUserBankNames,
                    "PAD" => LoadedSet?.PadUserBankNames,
                    _ => null
                };
                if (names is not null && bankNumber <= names.Count && !string.IsNullOrWhiteSpace(names[bankNumber - 1]))
                    return names[bankNumber - 1];
            }
            return ShortBankName(bank.FileName, ordinal);
        }

        private void AddRenameMenu(Button button, string bankFile)
        {
            var menu = new ContextMenuStrip();
            menu.Items.Add("Redenumește banca…", null, (_, _) => RenameBankTab(bankFile, button));
            button.ContextMenuStrip = menu;
        }

        private void RenameBankTab(string bankFile, Button button)
        {
            if (LoadedSet is null) return;
            using var dialog = new Form
            {
                Text = "Numele băncii",
                ClientSize = new Size(360, 112),
                StartPosition = FormStartPosition.CenterParent,
                FormBorderStyle = FormBorderStyle.FixedDialog,
                MaximizeBox = false,
                MinimizeBox = false,
                BackColor = Deck,
                ForeColor = TextColor
            };
            var input = new TextBox { Text = _customBankNames.GetValueOrDefault(bankFile, button.Text.Replace("\n", " ")), Left = 12, Top = 12, Width = 336 };
            var save = new Button { Text = "SALVEAZĂ", DialogResult = DialogResult.OK, Left = 248, Top = 56, Width = 100, Height = 34, BackColor = Orange, ForeColor = TextColor, FlatStyle = FlatStyle.Flat };
            dialog.Controls.Add(input); dialog.Controls.Add(save); dialog.AcceptButton = save;
            if (dialog.ShowDialog(FindForm()) != DialogResult.OK || string.IsNullOrWhiteSpace(input.Text)) return;
            var name = input.Text.Trim();
            _customBankNames[bankFile] = name;
            button.Text = name;
            try
            {
                if (!Directory.Exists(LoadedSet.Path)) throw new IOException("Redenumirea se poate salva pentru un SET deschis ca folder.");
                File.WriteAllText(Path.Combine(LoadedSet.Path, "SETORA-BANKNAMES.json"), JsonSerializer.Serialize(_customBankNames, new JsonSerializerOptions { WriteIndented = true }), Encoding.UTF8);
            }
            catch (Exception ex) { MessageBox.Show(FindForm(), ex.Message, "Numele nu au fost salvate", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
        }

        private void SelectBankGroupItem(int localIndex)
        {
            var banks = GetCategoryBanks();
            if (localIndex < 0 || localIndex >= banks.Count) return;
            _bank = banks[localIndex];
            _page = 0;
            _search.Clear();
            RefreshToneGrid();
        }

        private void UpdateBankButtonColors()
        {
            if (LoadedSet is null) return;
            var banks = GetCategoryBanks();
            for (var i = 0; i < _bankButtons.Count; i++)
            {
                var selected = i < banks.Count && ReferenceEquals(_bank, banks[i]);
                _bankButtons[i].BackColor = selected ? Color.FromArgb(72, 72, 72) : Tile;
                _bankButtons[i].ForeColor = selected ? Color.FromArgb(239, 135, 0) : TextColor;
            }
        }

        private static string ShortBankName(string file, int ordinal)
        {
            var name = Path.GetFileNameWithoutExtension(file).ToUpperInvariant();
            if (name.StartsWith("USERDK", StringComparison.Ordinal) && int.TryParse(name.AsSpan(6), out var drumKit)) return "User DK" + drumKit;
            if (name.StartsWith("USER", StringComparison.Ordinal) && int.TryParse(name.AsSpan(4), out var userBank)) return "User " + userBank;
            return "User " + ordinal;
        }

        private void SelectPage(int page)
        {
            _page = Math.Clamp(page, 0, 5);
            RefreshToneGrid();
        }

        private bool PageHasItems(int index)
        {
            var start = index * 8 + 1;
            var end = start + 8;
            if (_bank is not null && _queuedByPage[index].Any(item => item.BankFile.Equals(_bank.FileName, StringComparison.OrdinalIgnoreCase) && item.Slot >= start && item.Slot < end)) return true;
            if (_bank is null) return false;
            var query = _search.Text.Trim();
            return _bank.Programs.Any(program => program.Slot >= start && program.Slot < end
                && (query.Length == 0 || program.Name.Contains(query, StringComparison.OrdinalIgnoreCase)));
        }

        private void InvalidatePages()
        {
            for (var i = 0; i < _pages.Length; i++)
            {
                _pages[i].ForeColor = i == _page ? Color.FromArgb(238, 137, 16) : TextColor;
                _pages[i].Invalidate();
            }
        }

        private void RefreshSearchPage()
        {
            var query = _search.Text.Trim();
            var results = _bank?.Programs.Where(p => p.Name.Contains(query, StringComparison.OrdinalIgnoreCase)).ToArray() ?? Array.Empty<ProgramEntry>();
            if (query.Length > 0 && !results.Any(p => p.Slot >= _page * 8 + 1 && p.Slot < _page * 8 + 9))
            {
                var firstPage = results.Select(p => (p.Slot - 1) / 8).FirstOrDefault(-1);
                if (firstPage >= 0) _page = firstPage;
            }
        }

        private void TileClicked(object? sender, EventArgs e)
        {
            if (_category != "SOUND") return;
            if (sender is not Button { Tag: ProgramEntry program } button) return;
            foreach (var tile in _tiles) tile.FlatAppearance.BorderColor = Dark;
            button.FlatAppearance.BorderColor = Color.FromArgb(200, 118, 0);
            SelectedProgram = program;
            _select(program, this);
        }

        private void TileMouseDown(object? sender, MouseEventArgs e)
        {
            if (_category is not ("SOUND" or "KBD SET"))
            {
                _queueHint.Text = "Selectează KBD SET pentru a muta un KBD SET complet.";
                return;
            }
            if (e.Button != MouseButtons.Left || sender is not Button { Tag: ProgramEntry program } tile) return;
            if (_category == "KBD SET" && program.KbdSetRecord is null)
            {
                _queueHint.Text = "Înregistrarea completă a acestui KBD SET nu este disponibilă.";
                return;
            }
            if (_category == "SOUND" && program.SoundRecord is null) return;
            tile.Focus();
            _dragStart = e.Location;
            _dragCandidate = program;
        }

        private void TileMouseMove(object? sender, MouseEventArgs e)
        {
            if (_category is not ("SOUND" or "KBD SET") || e.Button != MouseButtons.Left || _dragCandidate is not { } program
                || sender is not Button tile) return;
            var dragSize = SystemInformation.DragSize;
            var threshold = new Rectangle(_dragStart.X - dragSize.Width / 2, _dragStart.Y - dragSize.Height / 2,
                dragSize.Width, dragSize.Height);
            if (threshold.Contains(e.Location)) return;
            _dragCandidate = null;
            var dragKey = Guid.NewGuid().ToString("N");
            DragPrograms[dragKey] = program;
            var dragData = new DataObject();
            dragData.SetData(DataFormats.UnicodeText, dragKey);
            using var ghost = new DragGhost(program.Name);
            using var animation = new System.Windows.Forms.Timer { Interval = 45 };
            animation.Tick += (_, _) => ghost.Animate(Cursor.Position);
            ghost.Animate(Cursor.Position);
            ghost.Show(FindForm());
            animation.Start();
            try { tile.DoDragDrop(dragData, DragDropEffects.Copy); }
            finally { animation.Stop(); ghost.Close(); DragPrograms.Remove(dragKey); }
        }

        private void TileDragEnter(object? sender, DragEventArgs e)
        {
            var allowed = false;
            if (e.Data?.GetData(DataFormats.UnicodeText) is string key && DragPrograms.TryGetValue(key, out var program))
                allowed = program.KbdSetRecord is not null ? _category == "KBD SET" : program.SoundRecord is not null && _category == "SOUND";
            e.Effect = allowed ? DragDropEffects.Copy : DragDropEffects.None;
            if (sender is Button tile && allowed) tile.BackColor = Color.FromArgb(0, 92, 83);
        }

        private void TileDragLeave(object? sender, EventArgs e)
        {
            if (sender is Button tile) tile.BackColor = Tile;
        }

        private void TileDragDrop(object? sender, DragEventArgs e)
        {
            if (_category is not ("SOUND" or "KBD SET") || e.Data?.GetData(DataFormats.UnicodeText) is not string dragKey
                || !DragPrograms.TryGetValue(dragKey, out var program) || sender is not Button tile) return;
            if (program.KbdSetRecord is not null && _category != "KBD SET") return;
            if (program.KbdSetRecord is null && _category != "SOUND") return;
            var tileIndex = Array.IndexOf(_tiles, tile);
            if (tileIndex >= 0) _queue(program, this, _tileTargetSlots[tileIndex]);
            tile.BackColor = Tile;
        }

        private void TilePaint(object? sender, PaintEventArgs e)
        {
            if (sender is not Button { Tag: ProgramEntry program } tile) return;
            var r = tile.ClientRectangle;
            using var corner = new SolidBrush(Color.FromArgb(201, 49, 40));
            e.Graphics.FillPolygon(corner, new[] { new Point(r.Right - 8, 0), new Point(r.Right, 0), new Point(r.Right, 8) });
            using var orangeBrush = new SolidBrush(Color.FromArgb(207, 121, 0));
            using var small = new Font("Tahoma", 6.5F, FontStyle.Bold);
            e.Graphics.DrawString(program.BankFile.Contains("DK", StringComparison.OrdinalIgnoreCase) ? "PAD" : "PA800", small, orangeBrush, 4, r.Bottom - 14);
            using var numBrush = new SolidBrush(Color.FromArgb(205, 205, 205));
            using var num = new Font("Tahoma", 7F, FontStyle.Bold);
            var detail = ExpertMode ? $"{program.Slot} · {program.SoundRecord?.DecompressedParameters.Length ?? 0} B" : program.Slot.ToString();
            var size = e.Graphics.MeasureString(detail, num);
            e.Graphics.DrawString(detail, num, numBrush, r.Right - size.Width - 4, r.Bottom - 14);
        }

        private void PagePaint(object? sender, PaintEventArgs e)
        {
            if (sender is not Button { Tag: int index } page) return;
            var color = PageHasItems(index) ? Color.FromArgb(41, 148, 73) : Color.FromArgb(201, 50, 50);
            using var brush = new SolidBrush(color);
            e.Graphics.FillRectangle(brush, 1, page.ClientSize.Height - 3, page.ClientSize.Width - 2, 2);
        }

        private static Button MakeHeaderButton(string text)
        {
            var button = MakeButton(text, Color.FromArgb(49, 51, 52));
            button.Dock = DockStyle.Fill;
            button.Margin = new Padding(1, 0, 1, 0);
            button.Font = new Font("Tahoma", 9F, FontStyle.Bold);
            button.FlatAppearance.BorderColor = Color.FromArgb(16, 17, 18);
            button.FlatAppearance.BorderSize = 1;
            button.FlatAppearance.MouseOverBackColor = Color.FromArgb(71, 73, 74);
            button.Paint += (_, e) =>
            {
                var selected = button.ForeColor == Color.FromArgb(238, 137, 16);
                var rect = Rectangle.Inflate(button.ClientRectangle, -1, -1);
                using var fill = new System.Drawing.Drawing2D.LinearGradientBrush(rect,
                    selected ? Color.FromArgb(112, 114, 115) : Color.FromArgb(78, 80, 81),
                    selected ? Color.FromArgb(55, 57, 58) : Color.FromArgb(39, 41, 42),
                    System.Drawing.Drawing2D.LinearGradientMode.Vertical);
                e.Graphics.FillRectangle(fill, rect);
                using var border = new Pen(selected ? Color.FromArgb(112, 113, 114) : Color.FromArgb(16, 17, 18));
                e.Graphics.DrawRectangle(border, rect);
                TextRenderer.DrawText(e.Graphics, button.Text, button.Font, rect, button.ForeColor,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
            };
            return button;
        }

        private static Button MakeSideButton(string text, bool fitFullName = false)
        {
            var button = MakeButton(text, Tile);
            button.Width = 62;
            button.Height = 31;
            button.Margin = new Padding(0, 1, 0, 1);
            button.Padding = new Padding(3, 0, 2, 2);
            button.TextAlign = fitFullName ? ContentAlignment.MiddleCenter : ContentAlignment.MiddleLeft;
            button.Font = new Font("Tahoma", 7.2F, FontStyle.Bold);
            if (fitFullName)
            {
                button.Text = string.Empty;
                button.Height = Math.Max(34, (WrapSideLabel(text, button.Font, button.Width - 8).Count(character => character == '\n') + 1) * 12 + 10);
                button.AutoEllipsis = false;
                button.AccessibleName = text;
                button.Paint += (_, e) =>
                {
                    var rect = Rectangle.Inflate(button.ClientRectangle, -3, -4);
                    TextRenderer.DrawText(e.Graphics, text, button.Font, rect, button.ForeColor,
                        TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.WordBreak | TextFormatFlags.NoPadding);
                };
            }
            button.FlatAppearance.BorderColor = Color.FromArgb(20, 21, 22);
            button.FlatAppearance.BorderSize = 1;
            button.Paint += (_, e) =>
            {
                var rect = button.ClientRectangle;
                using var underline = new SolidBrush(button.Enabled ? Color.FromArgb(41, 148, 73) : Color.FromArgb(58, 58, 58));
                e.Graphics.FillRectangle(underline, 1, rect.Bottom - 2, rect.Width - 2, 2);
            };
            return button;
        }

        private static string WrapSideLabel(string text, Font font, int maxWidth)
        {
            var lines = new List<string>();
            var line = string.Empty;
            foreach (var word in text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                var candidate = line.Length == 0 ? word : line + " " + word;
                if (TextRenderer.MeasureText(candidate, font, Size.Empty, TextFormatFlags.NoPadding).Width <= maxWidth)
                {
                    line = candidate;
                    continue;
                }

                if (line.Length > 0) lines.Add(line);
                line = word;
                if (TextRenderer.MeasureText(line, font, Size.Empty, TextFormatFlags.NoPadding).Width <= maxWidth) continue;

                var part = string.Empty;
                foreach (var character in word)
                {
                    var next = part + character;
                    if (part.Length > 0 && TextRenderer.MeasureText(next, font, Size.Empty, TextFormatFlags.NoPadding).Width > maxWidth)
                    {
                        lines.Add(part);
                        part = character.ToString();
                    }
                    else part = next;
                }
                line = part;
            }
            if (line.Length > 0) lines.Add(line);
            return lines.Count == 0 ? text : string.Join("\n", lines);
        }

        private static Button MakeActionButton(string text)
        {
            var button = MakeButton(text, Color.FromArgb(42, 44, 45));
            button.Dock = DockStyle.Fill;
            button.Margin = new Padding(0, 0, 0, 4);
            button.TextAlign = ContentAlignment.MiddleCenter;
            button.Padding = new Padding(4, 4, 4, 4);
            button.BackColor = Color.FromArgb(8, 9, 9);
            button.FlatAppearance.BorderColor = Color.FromArgb(13, 14, 15);
            button.FlatAppearance.BorderSize = 1;
            button.FlatAppearance.MouseOverBackColor = Color.FromArgb(67, 69, 70);
            return button;
        }

        private static void SetHeaderSelected(Button button, bool selected)
        {
            button.BackColor = selected ? Color.FromArgb(89, 91, 92) : Color.FromArgb(42, 44, 45);
            button.ForeColor = selected ? Color.FromArgb(238, 137, 16) : TextColor;
            button.FlatAppearance.BorderColor = selected ? Color.FromArgb(106, 107, 108) : Color.FromArgb(16, 17, 18);
        }
    }
}
