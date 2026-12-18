using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using FreePartition.Core.Cloning;
using FreePartition.Core.Disks;
using FreePartition.Core.Localization;
using FreePartition.Core.Operations;
using FreePartition.Core.Recovery;
using FreePartition.Core.Util;

namespace FreePartition.Wpf;

/// <summary>One line of the checks list.</summary>
public sealed record RecoveryCheckRow(RecoveryCheck Check)
{
    public string Title => Check.Title;
    public string Detail => Check.Detail;

    public string Symbol => Check.Level switch
    {
        CheckLevel.Ok => "✔",
        CheckLevel.Warning => "⚠",
        _ => "✖"
    };

    public Brush Brush => Check.Level switch
    {
        CheckLevel.Ok => Brushes.ForestGreen,
        CheckLevel.Warning => Brushes.DarkOrange,
        _ => Brushes.Firebrick
    };
}

/// <summary>
/// The only way to change the Windows recovery partition: check it (read-only), move it, or delete it, with Windows RE
/// turned off and on around the change. The work itself is <see cref="RecoveryPartitionWorkflow"/>.
/// </summary>
public partial class RecoveryPartitionWindow : Window
{
    private readonly RecoveryTarget _target;
    private readonly RecoveryAction _action;
    private readonly (long Start, long End) _freeRegion;
    private readonly bool _simulation;
    private readonly Func<Task<bool>> _confirmRawWrite;
    private readonly Action _refresh;
    private readonly FileLog _fileLog = new(FileLog.DefaultPath);
    private readonly List<CloneStepRow> _steps;
    private RecoveryPreflight? _preflight;
    private bool _running;
    private bool _changed;
    private bool _finished;

    private sealed record Destination(long Offset, string Text)
    {
        public override string ToString() => Text;
    }

    /// <param name="freeRegion">The partition plus the free space around it (move only).</param>
    /// <param name="confirmRawWrite">Asks about Controlled folder access before the raw copy; false = do not start.</param>
    /// <param name="refresh">Called when the window closes after the disks were changed.</param>
    public RecoveryPartitionWindow(RecoveryTarget target, RecoveryAction action, (long Start, long End) freeRegion, bool simulation,
        Func<Task<bool>> confirmRawWrite, Action refresh)
    {
        InitializeComponent();
        WindowFit.Apply(this);
        _target = target;
        _action = action;
        _freeRegion = freeRegion;
        _simulation = simulation;
        _confirmRawWrite = confirmRawWrite;
        _refresh = refresh;

        string subject = Loc.T("partition {0} of disk {1} ({2})", target.PartitionNumber, target.DiskNumber, ByteFormatter.Format(target.Size));
        _steps = (action == RecoveryAction.Delete ? RecoveryPartitionWorkflow.DeleteSteps : RecoveryPartitionWorkflow.MoveSteps)
            .Select(t => new CloneStepRow(t)).ToList();
        StepsList.ItemsSource = _steps;
        TxtSimulation.Visibility = simulation && action != RecoveryAction.Verify ? Visibility.Visible : Visibility.Collapsed;

        switch (action)
        {
            case RecoveryAction.Move:
                Title = Loc.T("Move recovery partition");
                TxtIntro.Text = Loc.T("Moves the Windows recovery partition ({0}) to another position on the same disk, for example to make room for the Windows partition to grow. The partition keeps its size, type, GUID, attributes, file system and label; only its position changes.", subject);
                TxtHow.Text = Loc.T("1. The Windows RE settings are saved (reagentc /info, ReAgent.xml, bcdedit /export).\n2. Windows RE is turned off with reagentc /disable, which keeps a copy of its image on the Windows drive.\n3. A hidden partition gets a free drive letter for the move (it is removed at the end).\n4. The partition is moved sector by sector.\n5. Windows RE is turned back on with reagentc /enable and checked with reagentc /info.\n6. The result is verified: partition entry, file system, label, image files, DISM and a file system scan.\nWindows RE is only turned off and on when it is registered on this partition.");
                TxtWarning.Text = "⚠ " + MovePartition.PowerLossWarning;
                TxtConfirm.Text = Loc.T("I backed up my files and the computer is plugged in.");
                BtnStart.Content = simulation ? Loc.T("Simulate move") : Loc.T("Move partition");
                break;

            case RecoveryAction.Delete:
                Title = Loc.T("Delete recovery partition");
                DestinationPanel.Visibility = Visibility.Collapsed;
                TxtIntro.Text = Loc.T("Deletes the Windows recovery partition ({0}). Everything on it is erased.", subject);
                TxtHow.Text = Loc.T("1. The Windows RE settings are saved (reagentc /info, ReAgent.xml, bcdedit /export).\n2. If Windows RE is registered on this partition, it is turned off with reagentc /disable, which copies its image to the Windows drive.\n3. The partition is deleted.\n4. Windows RE is turned back on with reagentc /enable: it then runs from the Windows drive, so \"Reset this PC\" and the repair options keep working.");
                TxtWarning.Text = Loc.T("⚠ The partition and everything on it are erased. This cannot be undone.");
                TxtConfirm.Text = Loc.T("I understand that the recovery partition will be erased and that Windows RE will run from the Windows drive.");
                BtnStart.Content = simulation ? Loc.T("Simulate deletion") : Loc.T("Delete partition");
                break;

            default:
                Title = Loc.T("Verify Windows RE");
                DestinationPanel.Visibility = WarningBox.Visibility = ProgressPanel.Visibility = Visibility.Collapsed;
                ChkConfirm.Visibility = BtnStart.Visibility = Visibility.Collapsed;
                TxtIntro.Text = Loc.T("Checks the Windows recovery partition ({0}) and the Windows RE settings. Nothing is changed.", subject);
                TxtHowTitle.Text = Loc.T("What is checked");
                TxtHow.Text = Loc.T("The partition type and table entry, where reagentc /info says Windows RE is, ReAgent.xml, and whether Winre.wim and boot.sdi are on the partition.");
                break;
        }

        Closing += OnClosing;
        Closed += (_, _) => { if (_changed) _refresh(); };
        Loaded += async (_, _) => await RunChecksAsync();
    }

    private Destination? SelectedDestination => CmbDestination.SelectedItem as Destination;

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (!_running) return;
        e.Cancel = true;
        MessageBox.Show(this, Loc.T("The operation is running and cannot be interrupted. Wait until it finishes."), Title,
            MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void Log(string line)
    {
        TxtLog.AppendText(line + Environment.NewLine);
        TxtLog.ScrollToEnd();
    }

    private async Task RunChecksAsync()
    {
        BtnStart.IsEnabled = BtnCheck.IsEnabled = false;
        TxtChecking.Visibility = Visibility.Visible;
        ChecksList.ItemsSource = null;
        try
        {
            var workflow = new RecoveryPartitionWorkflow(new PowerShellExecutor(), isWinPe: WinPeDetector.IsWinPe());
            _preflight = await workflow.CheckAsync(_target, _action, CancellationToken.None);
            ChecksList.ItemsSource = _preflight.Checks.Select(c => new RecoveryCheckRow(c)).ToList();
            if (_action == RecoveryAction.Move) await FillDestinationsAsync();
        }
        catch (Exception ex)
        {
            _preflight = null;
            ChecksList.ItemsSource = new[] { new RecoveryCheckRow(new RecoveryCheck(Loc.T("Checks"), CheckLevel.Blocked, ex.Message)) };
        }
        finally
        {
            TxtChecking.Visibility = Visibility.Collapsed;
            BtnCheck.IsEnabled = true;
            UpdateStart();
        }
    }

    /// <summary>The two useful positions: right after the partition before it, and at the end of the free space.</summary>
    private async Task FillDestinationsAsync()
    {
        CmbDestination.ItemsSource = null;
        var choices = new List<Destination>();
        DriveLayout layout;
        try
        {
            layout = await Task.Run(() => PhysicalDiskMover.LoadLayout(_target.DiskNumber));
        }
        catch (Exception ex)
        {
            Log("The partition table could not be read: " + ex.Message);
            return;
        }

        long step = (long)PartitionAlignment.Recommended;
        long low = Math.Max(Math.Max(_freeRegion.Start, layout.UsableStart), DriveLayout.FirstUsableOffset);
        long high = Math.Min(_freeRegion.End, layout.UsableEnd);
        long first = (low + step - 1) / step * step;
        long last = (high - _target.Size) / step * step;

        void Offer(long offset, string where)
        {
            if (offset == _target.Offset || choices.Any(c => c.Offset == offset)) return;
            try
            {
                layout.CheckMove(_target.PartitionNumber, _target.Offset, _target.Size, offset);
            }
            catch (InvalidOperationException)
            {
                return;
            }
            long distance = offset - _target.Offset;
            string size = ByteFormatter.Format(Math.Abs(distance));
            choices.Add(new Destination(offset, distance > 0
                ? Loc.T("{0}: starts at {1:N0} bytes ({2} later)", where, offset, size)
                : Loc.T("{0}: starts at {1:N0} bytes ({2} earlier)", where, offset, size)));
        }

        Offer(first, Loc.T("Start of the free space (right after the partition before it)"));
        Offer(last, Loc.T("End of the free space (right before the next partition or the end of the disk)"));

        CmbDestination.ItemsSource = choices;
        if (choices.Count > 0)
        {
            // Usually the partition sits right after Windows and goes to the end, so Windows can grow.
            CmbDestination.SelectedItem = choices.FirstOrDefault(c => c.Offset > _target.Offset) ?? choices[0];
        }
        else
        {
            Log("There is no free space next to the partition to move it into.");
        }
    }

    private void Input_Changed(object sender, RoutedEventArgs e) => UpdateStart();

    private void UpdateStart()
    {
        if (_running || _finished || _action == RecoveryAction.Verify)
        {
            BtnStart.IsEnabled = false;
            return;
        }
        BtnStart.IsEnabled = _preflight is { Blocked: false }
                             && ChkConfirm.IsChecked == true
                             && (_action != RecoveryAction.Move || SelectedDestination is not null);
    }

    private async void Check_Click(object sender, RoutedEventArgs e) => await RunChecksAsync();

    private async void Start_Click(object sender, RoutedEventArgs e)
    {
        if (_preflight is not { Blocked: false } preflight) return;
        long newOffset = SelectedDestination?.Offset ?? 0;

        string question = _action == RecoveryAction.Move
            ? Loc.T("Move the recovery partition to {0:N0} bytes?\n\n{1}", newOffset, MovePartition.PowerLossWarning)
            : Loc.T("Delete the recovery partition now? Everything on it is erased.");
        if (!_simulation)
        {
            if (MessageBox.Show(this, question, Title, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
                return;
            if (_action == RecoveryAction.Move && !await _confirmRawWrite())
                return;
        }

        foreach (var step in _steps) step.State = CloneStepState.Pending;
        TxtLog.Clear();
        _running = true;
        BtnStart.IsEnabled = BtnCheck.IsEnabled = BtnClose.IsEnabled = ChkConfirm.IsEnabled = CmbDestination.IsEnabled = false;
        if (!_simulation) _changed = true;

        var log = new Progress<string>(Log);
        RecoveryWorkflowResult result;
        try
        {
            var workflow = new RecoveryPartitionWorkflow(new PowerShellExecutor(),
                backupRoot: Path.GetDirectoryName(FileLog.DefaultPath), fileLog: _fileLog);
            result = _action == RecoveryAction.Move
                ? await workflow.MoveAsync(preflight, newOffset, _simulation, (i, s) => _steps[i].State = s, log, CancellationToken.None)
                : await workflow.DeleteAsync(preflight, _simulation, (i, s) => _steps[i].State = s, log, CancellationToken.None);
        }
        catch (Exception ex)
        {
            result = new RecoveryWorkflowResult(false, false, "FAILED: " + ex.Message, "Unknown: check it with reagentc /info.", [], null);
            Log("Failed: " + ex.Message);
            _fileLog.Log("Recovery partition: FAILED: " + ex.Message);
        }
        finally
        {
            _running = false;
            BtnClose.IsEnabled = true;
        }

        // The workflow already wrote its own (English) lines to the file log; the result text is translated, so log only the outcome.
        _fileLog.Log($"Recovery partition result: partition ok={result.PartitionOk}, Windows RE ok={result.WinReOk}, warnings={result.Warnings.Count}");
        // After a real run the partition list is out of date: checking again would compare against the old position.
        _finished = !_simulation;
        BtnCheck.IsEnabled = _simulation;
        ChkConfirm.IsEnabled = CmbDestination.IsEnabled = _simulation;
        ChkConfirm.IsChecked = false;
        UpdateStart();

        var icon = !result.PartitionOk ? MessageBoxImage.Error
            : result.Success ? MessageBoxImage.Information
            : MessageBoxImage.Warning;
        string tail = result.PartitionOk && result.WinReOk && _action == RecoveryAction.Move && !_simulation
            ? Loc.T("\n\nTo test Windows RE for real, run \"reagentc /boottore\" as administrator and restart: the blue \"Choose an option\" screen should appear (click Continue to go back to Windows).")
            : "";
        MessageBox.Show(this, result.Message + tail, Title, MessageBoxButton.OK, icon);
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
