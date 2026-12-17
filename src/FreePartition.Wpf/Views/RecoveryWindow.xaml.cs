using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using FreePartition.Core.Disks;
using FreePartition.Core.Localization;
using FreePartition.Core.Ntfs;
using FreePartition.Core.Util;
using Microsoft.Win32;

namespace FreePartition.Wpf;

/// <summary>
/// A volume the recovery window can scan: a drive letter, or the GUID path of a volume that has none
/// (<see cref="Key"/> is what the scan opens; <see cref="Display"/> is what the list shows).
/// </summary>
public sealed record RecoverySource(string Key, string Display, string? FileSystem)
{
    public override string ToString() => Display;

    public static RecoverySource ForPartition(
        string volumePath, int disk, int partition, string? label, string? fileSystem, string capacity) =>
        new(volumePath,
            string.IsNullOrEmpty(label)
                ? Loc.T("Disk {0}, partition {1} ({2}, {3})", disk, partition, fileSystem, capacity)
                : Loc.T("Disk {0}, partition {1} {2} ({3}, {4})", disk, partition, label, fileSystem, capacity),
            fileSystem);
}

/// <summary>MFT scan and recovery of deleted files (read-only on the source).</summary>
public partial class RecoveryWindow : Window
{
    private CancellationTokenSource? _cts;
    private bool _busy;
    private bool _recovering;
    private ScanResult? _result;
    private readonly HashSet<long> _checked = new();   // MFT record numbers of the checked files
    private readonly ObservableCollection<RecoverySource> _sources = new();

    public RecoveryWindow(RecoverySource? initial = null)
    {
        InitializeComponent();
        WindowFit.Apply(this);
        CmbCategory.ItemsSource = Enum.GetValues<FileCategory>();
        CmbCategory.SelectedIndex = 0;
        CmbMinUnit.ItemsSource = CmbMaxUnit.ItemsSource = SizeUnits.Select(u => u.Name).ToList();
        CmbMinUnit.SelectedIndex = CmbMaxUnit.SelectedIndex = 1;   // MB
        CmbDrives.ItemsSource = _sources;
        LoadDrives(initial);
        _ = LoadDiskInfoAsync();
    }

    /// <summary>Keys (letter or GUID path) of the volumes that sit on an SSD (filled in the background: WMI can be slow).</summary>
    private readonly HashSet<string> _ssdDrives = new();

    /// <summary>
    /// Fills in, in the background (WMI can be slow), what the quick list of lettered drives cannot know: which volumes
    /// sit on an SSD, and the volumes without a drive letter, which Windows still lets a scan open by their GUID path.
    /// </summary>
    private async Task LoadDiskInfoAsync()
    {
        try
        {
            var disks = await Task.Run(DiskService.ListDisks);
            foreach (var disk in disks)
            {
                foreach (var partition in disk.Partitions)
                {
                    foreach (var volume in partition.Volumes)
                    {
                        string? key = volume.Letter.Length > 0 ? char.ToUpperInvariant(volume.Letter[0]).ToString() : volume.VolumePath;
                        if (key is null) continue;

                        if (disk.IsSsd) _ssdDrives.Add(key);
                        if (volume.Letter.Length == 0 && CanScan(volume.FileSystem) && _sources.All(s => s.Key != key))
                        {
                            _sources.Add(RecoverySource.ForPartition(key, disk.Index, partition.Number, volume.Label,
                                volume.FileSystem, ByteFormatter.Format(volume.Size)));
                            _formats[key] = volume.FileSystem!;
                        }
                    }
                }
            }
            if (CmbDrives.SelectedItem is null && _sources.Count > 0)
                CmbDrives.SelectedIndex = 0;
            UpdateTrimWarning();
        }
        catch (Exception ex) when (ex is System.Management.ManagementException or UnauthorizedAccessException)
        {
            // No warning is better than a failed window: the scan itself does not depend on this.
        }
    }

    private void CmbDrives_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        UpdateTrimWarning();
        UpdateCarveOption();
    }

    /// <summary>File systems the carver can read: only the MFT scan needs NTFS.</summary>
    private static readonly string[] SupportedFormats = ["NTFS", "FAT", "FAT32", "exFAT"];

    /// <summary>Whether a volume with this file system can be scanned.</summary>
    public static bool CanScan(string? fileSystem) =>
        fileSystem is not null && SupportedFormats.Contains(fileSystem, StringComparer.OrdinalIgnoreCase);

    /// <summary>File system of each listed drive, by key (letter or GUID path).</summary>
    private readonly Dictionary<string, string> _formats = new();

    private bool IsNtfs(RecoverySource source) =>
        _formats.TryGetValue(source.Key, out var format) && string.Equals(format, "NTFS", StringComparison.OrdinalIgnoreCase);

    /// <summary>Carving is the only way to scan a FAT/exFAT drive, so it is forced on there; on NTFS it is the user's choice.</summary>
    private void UpdateCarveOption()
    {
        if (CmbDrives.SelectedItem is not RecoverySource drive) return;

        bool ntfs = IsNtfs(drive);
        ChkCarve.IsChecked = !ntfs;
        ChkCarve.IsEnabled = ntfs && !_busy;
        UpdateCarveNote();
    }

    private const string CarvedFormats =
        "JPEG, PNG, GIF, BMP, WebP, PSD, PDF, DOCX/XLSX/PPTX, ZIP, 7z, MP4/MOV/HEIC, WAV, AVI, SQLite, EXE/DLL";

    private void ChkCarve_Changed(object sender, RoutedEventArgs e) => UpdateCarveNote();

    private void UpdateCarveNote()
    {
        bool carve = ChkCarve.IsChecked == true;
        bool ntfs = CmbDrives.SelectedItem is RecoverySource drive && IsNtfs(drive);

        TxtCarveNote.Visibility = carve ? Visibility.Visible : Visibility.Collapsed;
        TxtCarveNote.Text = !ntfs
            ? Loc.T("This drive is not NTFS, so files are searched by their content ({0}). They come back without their original names and folders, and a fragmented file may be incomplete.", CarvedFormats)
            : Loc.T("Files are searched by their content ({0}) instead of the MFT. This reads the whole drive, so it is slow; the files come back without their original names and folders.", CarvedFormats);
    }

    private void UpdateTrimWarning() =>
        TrimWarning.Visibility = CmbDrives.SelectedItem is RecoverySource drive && _ssdDrives.Contains(drive.Key)
            ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>A scan can be interrupted after a confirmation; copying recovered files cannot, so closing waits for it.</summary>
    private void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_recovering)
        {
            MessageBox.Show(this, Loc.T("Files are being recovered. Wait until the recovery finishes before closing this window."),
                Loc.T("Recovery in progress"), MessageBoxButton.OK, MessageBoxImage.Information);
            e.Cancel = true;
        }
        else if (_busy && MessageBox.Show(this, Loc.T("A scan is running. Stop it and close this window?"),
                     Loc.T("Scan in progress"), MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
        {
            e.Cancel = true;
        }
    }

    private void Window_Closed(object? sender, EventArgs e)
    {
        _cts?.Cancel();
    }

    /// <summary>Lists the lettered drives now; the volumes without a letter join later (<see cref="LoadDiskInfoAsync"/>).</summary>
    private void LoadDrives(RecoverySource? initial)
    {
        var candidates = DriveInfo.GetDrives()
            .Where(d => d.IsReady
                        && (d.DriveType == DriveType.Fixed || d.DriveType == DriveType.Removable)
                        && CanScan(d.DriveFormat))
            .ToList();

        _formats.Clear();
        _sources.Clear();
        foreach (var drive in candidates)
        {
            string letter = drive.Name.TrimEnd('\\', ':');
            _formats[letter] = drive.DriveFormat;
            _sources.Add(new RecoverySource(letter, $"{letter}:", drive.DriveFormat));
        }

        // A volume chosen in the main window may have no letter, so the quick list does not have it yet.
        if (initial is { FileSystem: { } fileSystem } && _sources.All(s => !string.Equals(s.Key, initial.Key, StringComparison.OrdinalIgnoreCase)))
        {
            _formats[initial.Key] = fileSystem;
            _sources.Add(initial);
        }

        var chosen = initial is null ? null : _sources.FirstOrDefault(s => string.Equals(s.Key, initial.Key, StringComparison.OrdinalIgnoreCase));
        if (chosen is not null)
            CmbDrives.SelectedItem = chosen;
        else if (_sources.Count > 0)
            CmbDrives.SelectedIndex = 0;
    }

    private async void BtnScan_Click(object sender, RoutedEventArgs e)
    {
        if (CmbDrives.SelectedItem is not RecoverySource source)
        {
            MessageBox.Show(this, Loc.T("No NTFS, FAT32 or exFAT drive available."), Loc.T("Notice"));
            return;
        }
        string drive = source.Key;

        bool carve = ChkCarve.IsChecked == true;

        _cts?.Dispose();
        _cts = new CancellationTokenSource();

        ToggleScan(running: true);
        FilesTree.ItemsSource = null;
        _checked.Clear();
        UpdateRecoverButton();
        _result = null;
        Progress.Value = 0;

        bool carving = carve;
        _lastProgress = null;
        _scanClock.Restart();
        var progress = new Progress<ScanProgress>(p =>
        {
            Progress.Value = p.Percent;
            if (carving)
            {
                _lastProgress = p;
                ShowCarvingStatus();
                return;
            }

            TxtFileStatus.Text = p.Phase is { } phase
                    ? Loc.T("{0} — {1:N0} deleted file(s) found", phase, p.DeletedFound)
                    : Loc.T("Analyzing the MFT... {0:0}% — {1:N0} deleted file(s) found", p.Percent, p.DeletedFound);
        });

        try
        {
            if (!carve)
            {
                try
                {
                    _result = await new DeletedFileScanner().ScanAsync(drive, progress, _cts.Token);
                }
                catch (Exception ex) when (ex is InvalidDataException or IOException)
                {
                    // The MFT cannot be read: carving does not depend on it, so it becomes the way to scan this drive.
                    carving = true;
                    ChkCarve.IsChecked = true;
                    TxtFileStatus.Text = Loc.T("The MFT could not be read ({0}). Searching by file signature instead...", ex.Message);
                }
            }

            if (carving)
            {
                _lastProgress = null;
                _scanClock.Restart();   // the elapsed time and speed shown are those of the carving, not of the MFT attempt
                _result = await new FileCarver().ScanAsync(drive, progress, _cts.Token);
            }

            RebuildTree();

            // A canceled carving scan still lists what it found: the search was already done.
            if (_result!.Canceled)
            {
                TxtFileStatus.Text =
                    Loc.T("Scan canceled: {0:N0} file(s) found in the first {1} of the drive.",
                        _result.Files.Count, ByteFormatter.Format(_result.RecordsAnalyzed * _result.BytesPerCluster));
                return;
            }

            Progress.Value = 100;
            TxtFileStatus.Text = carving
                ? Loc.T("{0:N0} file(s) found by signature in {1:0.0}s ({2} scanned).",
                    _result!.Files.Count, _result.Duration.TotalSeconds, ByteFormatter.Format(_result.RecordsAnalyzed * _result.BytesPerCluster))
                : Loc.T("{0:N0} deleted file(s) in {1:0.0}s ({2:N0} records analyzed).",
                    _result!.Files.Count, _result.Duration.TotalSeconds, _result.RecordsAnalyzed);
        }
        catch (OperationCanceledException)
        {
            TxtFileStatus.Text = Loc.T("Scan canceled.");
        }
        catch (Exception ex)
        {
            TxtFileStatus.Text = Loc.T("Scan failed.");
            MessageBox.Show(this, ex.Message, Loc.T("Error"), MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            ToggleScan(running: false);
        }
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e) => _cts?.Cancel();

    private readonly System.Diagnostics.Stopwatch _scanClock = new();
    private ScanProgress? _lastProgress;
    private System.Windows.Threading.DispatcherTimer? _ticker;

    /// <summary>Carving reports only every few MB, and a big drive moves the percentage rarely: the clock proves it is alive.</summary>
    private void ShowCarvingStatus()
    {
        if (!_busy || _lastProgress is not { } p) return;

        TxtFileStatus.Text = ScanStatusFormatter.Carving(p.RecordsAnalyzed, p.TotalRecords, _scanClock.Elapsed, p.DeletedFound);
    }

    private void ToggleScan(bool running)
    {
        if (running)
        {
            _ticker ??= new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _ticker.Tick -= Ticker_Tick;
            _ticker.Tick += Ticker_Tick;
            _ticker.Start();
        }
        else
        {
            _ticker?.Stop();
        }

        BtnScan.IsEnabled = !running;
        BtnCancel.IsEnabled = running;
        CmbDrives.IsEnabled = !running;
        ChkCarve.IsEnabled = !running && CmbDrives.SelectedItem is RecoverySource drive && IsNtfs(drive);
        _busy = running;
        UpdateRecoverButton();
    }

    private void Ticker_Tick(object? sender, EventArgs e) => ShowCarvingStatus();

    private void RebuildTree()
    {
        if (_result is null) return;

        var filter = BuildFilter();
        var files = filter.Apply(_result.Files);

        var root = FolderNode.Build(files);
        FilesTree.ItemsSource = TreeNode.Build(root, expandAll: !filter.IsEmpty,
            isChecked: f => _checked.Contains(f.MftRecordNumber),
            onFileChecked: (f, isChecked) =>
            {
                if (isChecked) _checked.Add(f.MftRecordNumber); else _checked.Remove(f.MftRecordNumber);
                UpdateRecoverButton();
            });
    }

    private void UpdateRecoverButton()
    {
        BtnRecover.IsEnabled = !_busy && _checked.Count > 0;
        BtnRecover.Content = _checked.Count > 0 ? Loc.T("Recover checked ({0:N0})…", _checked.Count) : Loc.T("Recover checked…");
        BtnThumbnails.IsEnabled = !_busy && _result is { Files.Count: > 0 };
    }

    private void BtnThumbnails_Click(object sender, RoutedEventArgs e)
    {
        var result = _result;
        if (result is null) return;

        // Same list the tree shows, so the filters narrow the gallery too.
        var images = BuildFilter().Apply(result.Files)
            .Where(f => f.IsRecoverable && (FilePreviewReader.KindOf(f.Name) == PreviewKind.Image || FilePreviewReader.HasIcon(f.Name)))
            .ToList();
        if (images.Count == 0)
        {
            MessageBox.Show(this, Loc.T("There are no images or programs to show in the current list."), Loc.T("Notice"));
            return;
        }

        new ThumbnailWindow(result, images, _checked, UpdateRecoverButton) { Owner = this }.ShowDialog();
        RebuildTree();   // the tree check boxes follow what was checked in the gallery
    }

    private void TxtFilter_TextChanged(object sender, TextChangedEventArgs e) => RebuildTree();

    private void Filter_Changed(object sender, EventArgs e) => RebuildTree();

    private void BtnClearFilters_Click(object sender, RoutedEventArgs e)
    {
        TxtFilter.Clear();
        TxtMinSize.Clear();
        TxtMaxSize.Clear();
        CmbCategory.SelectedIndex = 0;
        DateFrom.SelectedDate = null;
        DateTo.SelectedDate = null;
        RebuildTree();
    }

    private static readonly (string Name, long Bytes)[] SizeUnits = [("KB", 1L << 10), ("MB", 1L << 20), ("GB", 1L << 30)];

    private RecoveryFilter BuildFilter() => new()
    {
        NameContains = TxtFilter.Text.Trim(),
        Category = CmbCategory.SelectedItem is FileCategory category ? category : FileCategory.All,
        MinSize = ParseSize(TxtMinSize.Text, CmbMinUnit.SelectedIndex),
        MaxSize = ParseSize(TxtMaxSize.Text, CmbMaxUnit.SelectedIndex),
        ModifiedFrom = DateFrom.SelectedDate,
        ModifiedTo = DateTo.SelectedDate
    };

    /// <summary>Size in bytes, or null when the box is empty or not a valid number.</summary>
    private static long? ParseSize(string text, int unitIndex)
    {
        if (unitIndex < 0 || !decimal.TryParse(text.Trim(), System.Globalization.NumberStyles.Number,
                System.Globalization.CultureInfo.CurrentCulture, out var value) || value < 0)
            return null;
        return (long)(value * SizeUnits[unitIndex].Bytes);
    }

    private int _previewVersion;

    private async void FilesTree_SelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        int version = ++_previewVersion;
        ClearPreview();

        var result = _result;
        if (result is null || e.NewValue is not TreeNode { File: { } file }) return;

        if (!file.IsRecoverable)
        {
            TxtPreviewInfo.Text = Loc.T("No preview: the file is compressed, encrypted or has no data.");
            return;
        }

        TxtPreviewInfo.Text = Loc.T("Loading preview...");
        try
        {
            var preview = await Task.Run(() => FilePreviewReader.Read(result, file));
            if (version != _previewVersion) return;   // another file was selected meanwhile

            ShowPreview(preview, file);

            if (FilePreviewReader.HasIcon(file.Name))
            {
                var icon = await Task.Run(() => LoadIcon(result, file));
                if (version == _previewVersion && icon is not null)
                {
                    ImgIcon.Source = icon;
                    ImgIcon.Visibility = Visibility.Visible;
                }
            }
        }
        catch (Exception ex)
        {
            if (version == _previewVersion) TxtPreviewInfo.Text = Loc.T("Preview failed: {0}", ex.Message);
        }
    }

    /// <summary>The program's icon, or null when it has none or cannot be read: the hex dump is shown anyway.</summary>
    private static System.Windows.Media.Imaging.BitmapSource? LoadIcon(ScanResult result, DeletedFile file)
    {
        try
        {
            return FilePreviewReader.ReadIcon(result, file) is { } ico ? IconDecoder.Largest(ico) : null;
        }
        catch (Exception ex) when (ex is NotSupportedException or InvalidOperationException or FileFormatException
                                       or IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    private void ShowPreview(FilePreview preview, DeletedFile file)
    {
        string note = file.Chance switch
        {
            RecoveryChance.Low => Loc.T(" The clusters may have been overwritten, so the content can be wrong."),
            RecoveryChance.Overwritten => Loc.T(" The data was overwritten with zeros: there is nothing left to recover."),
            _ => ""
        };

        if (preview.Kind == PreviewKind.Image)
        {
            try
            {
                using var stream = new MemoryStream(preview.Data);
                var bitmap = new System.Windows.Media.Imaging.BitmapImage();
                bitmap.BeginInit();
                bitmap.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
                bitmap.StreamSource = stream;
                bitmap.EndInit();
                bitmap.Freeze();

                ImgPreview.Source = bitmap;
                ImgPreview.Visibility = Visibility.Visible;
                TxtPreviewInfo.Text = Loc.T("{0} x {1} px.", bitmap.PixelWidth, bitmap.PixelHeight) + note;
                return;
            }
            catch (Exception ex) when (ex is NotSupportedException or InvalidOperationException or FileFormatException)
            {
                // Damaged image: show the raw bytes instead.
                preview = preview with { Kind = PreviewKind.Hex, Text = FilePreviewReader.FormatHex(preview.Data.AsSpan(0, Math.Min(preview.Data.Length, FilePreviewReader.MaxHexBytes))) };
                note = Loc.T(" The image could not be decoded (damaged or overwritten).") + note;
            }
        }

        TxtPreview.Text = preview.Text;
        TxtPreview.Visibility = Visibility.Visible;
        TxtPreviewInfo.Text = (preview.Truncated ? Loc.T("Showing the first {0}.", ByteFormatter.Format(preview.Data.Length)) : "") + note;
    }

    private void ClearPreview()
    {
        ImgPreview.Source = null;
        ImgPreview.Visibility = Visibility.Collapsed;
        ImgIcon.Source = null;
        ImgIcon.Visibility = Visibility.Collapsed;
        TxtPreview.Clear();
        TxtPreview.Visibility = Visibility.Collapsed;
        TxtPreviewInfo.Text = "";
    }

    private async void BtnRecover_Click(object sender, RoutedEventArgs e)
    {
        var result = _result;
        if (result is null) return;

        var selected = result.Files.Where(f => _checked.Contains(f.MftRecordNumber)).ToList();
        if (selected.Count == 0)
        {
            MessageBox.Show(this, Loc.T("Check at least one file in the tree."), Loc.T("Notice"));
            return;
        }

        var dialog = new OpenFolderDialog { Title = Loc.T("Destination folder (must be on ANOTHER disk, not {0})", VolumeNames.Describe(result.Drive)) };
        if (dialog.ShowDialog(this) != true) return;
        string destination = dialog.FolderName;

        _busy = _recovering = true;
        UpdateRecoverButton();
        TxtFileStatus.Text = Loc.T("Recovering {0} file(s)...", selected.Count);

        int recovered = 0;
        var errors = new List<string>();
        var recoverer = new FileRecoverer();

        await Task.Run(() =>
        {
            foreach (var file in selected)
            {
                try
                {
                    recoverer.Recover(result, file, destination, keepFolders: true);
                    recovered++;
                }
                catch (Exception ex)
                {
                    errors.Add($"{file.Name}: {ex.Message}");
                }
            }
        });

        _busy = _recovering = false;
        UpdateRecoverButton();
        TxtFileStatus.Text = Loc.T("{0} file(s) recovered to {1}.", recovered, destination);

        if (errors.Count > 0)
        {
            MessageBox.Show(this,
                Loc.T("{0:N0} of {1:N0} file(s) recovered to {2}.\n\n{3} file(s) could not be recovered:\n\n",
                    recovered, selected.Count, destination, errors.Count) + string.Join("\n", errors.Take(10)),
                Loc.T("Partial recovery"), MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        else
        {
            MessageBox.Show(this, Loc.T("{0:N0} file(s) recovered to {1}.", recovered, destination),
                Loc.T("Recovery finished"), MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }
}
