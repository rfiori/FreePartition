using System.ComponentModel;
using FreePartition.Core.Cloning;
using FreePartition.Core.Disks;
using FreePartition.Core.Localization;
using FreePartition.Core.Operations;
using FreePartition.Core.Util;

namespace FreePartition.Core.Recovery;

public enum CheckLevel { Ok, Warning, Blocked }

/// <summary>One line of the checks shown before anything is done.</summary>
public sealed record RecoveryCheck(string Title, CheckLevel Level, string Detail);

/// <summary>The recovery partition the user picked, as the main window saw it.</summary>
public sealed record RecoveryTarget(int DiskNumber, int PartitionNumber, long Offset, long Size);

public enum RecoveryAction { Verify, Move, Delete }

/// <summary>What the read-only checks found. Nothing was changed to get it.</summary>
public sealed record RecoveryPreflight(
    RecoveryTarget Target, RecoveryAction Action, RecoveryProbe? Probe, PartitionIdentity? Identity, IReadOnlyList<RecoveryCheck> Checks)
{
    /// <summary>Windows RE is enabled and registered on this very partition.</summary>
    public bool WinReHere => Probe?.Location?.IsOn(Target.DiskNumber, Target.PartitionNumber) == true;

    public bool Blocked => Probe is null || Checks.Any(c => c.Level == CheckLevel.Blocked);
}

/// <summary>
/// The result in two parts, because they can differ: the partition can be moved correctly and Windows RE still not be
/// registered again. Neither is reported as done when it is not.
/// </summary>
public sealed record RecoveryWorkflowResult(
    bool PartitionOk, bool WinReOk, string PartitionText, string WinReText, IReadOnlyList<string> Warnings, string? BackupFolder)
{
    public bool Success => PartitionOk && WinReOk && Warnings.Count == 0;

    public string Message =>
        Loc.T("Partition: {0}", PartitionText) + "\n\n" + Loc.T("Windows RE: {0}", WinReText) +
        (Warnings.Count > 0 ? "\n\n" + Loc.T("Warnings:") + "\n• " + string.Join("\n• ", Warnings) : "") +
        (BackupFolder is null ? "" : "\n\n" + Loc.T("The original Windows RE settings were saved in:") + "\n" + BackupFolder);
}

/// <summary>
/// Moves or deletes the Windows recovery partition the way Windows supports: Windows RE is turned off with
/// <c>reagentc /disable</c> first (which keeps a copy of its image on the Windows drive), the partition is moved with the
/// same raw copy as "Move partition" (only its start changes: type, GUID, attributes, file system and label stay), and
/// Windows RE is turned back on with <c>reagentc /enable</c>, falling back to <c>/setreimage</c>. A hidden partition gets
/// a temporary drive letter only while it is moved and checked. ReAgent.xml and the boot store are never edited by hand.
/// </summary>
public sealed class RecoveryPartitionWorkflow(
    ICommandExecutor executor,
    IPartitionMover? mover = null,
    Func<int, DriveLayout>? loadLayout = null,
    Func<IReadOnlyCollection<char>>? usedLetters = null,
    string? backupRoot = null,
    IOperationLog? fileLog = null,
    bool isWinPe = false)
{
    public static IReadOnlyList<string> MoveSteps =>
    [
        Loc.T("Save the Windows RE settings"),
        Loc.T("Turn off Windows RE (reagentc /disable)"),
        Loc.T("Give the partition a temporary drive letter"),
        Loc.T("Move the partition"),
        Loc.T("Turn Windows RE back on (reagentc /enable)"),
        Loc.T("Verify the result"),
        Loc.T("Remove the temporary drive letter")
    ];

    public static IReadOnlyList<string> DeleteSteps =>
    [
        Loc.T("Save the Windows RE settings"),
        Loc.T("Turn off Windows RE (reagentc /disable)"),
        Loc.T("Delete the partition"),
        Loc.T("Turn Windows RE back on from the Windows drive (reagentc /enable)"),
        Loc.T("Verify the result")
    ];

    private const int MoveBackup = 0, MoveDisable = 1, MoveLetter = 2, MoveCopy = 3, MoveEnable = 4, MoveVerify = 5, MoveUnletter = 6;
    private const int DeleteBackup = 0, DeleteDisable = 1, DeleteRemove = 2, DeleteEnable = 3, DeleteVerify = 4;

    /// <summary>Room left on the Windows drive on top of the image that reagentc /disable copies there.</summary>
    public const long SystemDriveMargin = 256L << 20;

    /// <summary>Assumed image size when it cannot be read (a Windows 11 Winre.wim is about 500–700 MB).</summary>
    private const long DefaultWimSize = 1L << 30;

    /// <summary>
    /// WinPE cannot update the registration of the installed Windows, and someone there may be repairing a Windows that
    /// does not start, with Windows RE among the tools needed for that. So the partition is not moved or deleted.
    /// </summary>
    public static string WinPeMessage =>
        Loc.T("The recovery partition cannot be moved or deleted from WinPE. Start Windows and use FreePartition there. If Windows does not start, leave this partition as it is: you may need it to repair Windows.");

    private static string ManualEnable =>
        Loc.T("Open a Command Prompt as administrator and run \"reagentc /enable\", then \"reagentc /info\" to check it.");

    /// <summary>
    /// A text that is both shown and logged: the log gets its English form, the caller the (translated) text.
    /// </summary>
    private static string Say(Func<string> text, Action<string> note)
    {
        string english;
        using (Loc.English()) english = text();
        note(english);
        return text();
    }

    private readonly IPartitionMover _mover = mover ?? new PhysicalDiskMover();
    private readonly Func<int, DriveLayout> _loadLayout = loadLayout ?? PhysicalDiskMover.LoadLayout;
    private readonly Func<IReadOnlyCollection<char>> _usedLetters = usedLetters ?? DefaultUsedLetters;
    private readonly IOperationLog _fileLog = fileLog ?? new NullLog();

    // ------------------------------------------------------------------ Checks (read-only)

    /// <summary>Reads the partition and the Windows RE settings and says what would stop <paramref name="action"/>.</summary>
    public async Task<RecoveryPreflight> CheckAsync(RecoveryTarget target, RecoveryAction action, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(target);
        var checks = new List<RecoveryCheck>();
        void Add(string title, CheckLevel level, string detail) => checks.Add(new RecoveryCheck(title, level, detail));

        var (probe, probeError) = await ProbeAsync(target.DiskNumber, target.PartitionNumber, ct);
        if (probe is null)
        {
            Add(Loc.T("Partition"), CheckLevel.Blocked, Loc.T("The partition could not be read: {0}", probeError));
            return new RecoveryPreflight(target, action, null, null, checks);
        }

        // The partition is still the one the user saw.
        if (probe.Offset != target.Offset || probe.Size != target.Size)
            Add(Loc.T("Partition"), CheckLevel.Blocked,
                Loc.T("Partition {0} of disk {1} is no longer where it was when the list was read. Refresh the disks.", target.PartitionNumber, target.DiskNumber));
        else
            Add(Loc.T("Partition"), CheckLevel.Ok,
                Loc.T("Disk {0}, partition {1}: starts at {2:N0} bytes, {3}, {4}{5}{6}.",
                    target.DiskNumber, target.PartitionNumber, target.Offset, ByteFormatter.Format(target.Size),
                    probe.FileSystem ?? Loc.T("unknown file system"),
                    string.IsNullOrEmpty(probe.Label) ? "" : Loc.T(", label \"{0}\"", probe.Label),
                    probe.Letter is { } shown ? Loc.T(", drive letter {0}:", shown) : Loc.T(", hidden (no drive letter)")));

        // The type, not the label: a label can be anything.
        if (probe.IsRecoveryType)
            Add(Loc.T("Partition type"), CheckLevel.Ok, probe.GptType is not null
                ? Loc.T("Windows recovery partition (GPT type {0}).", RecoveryProbe.RecoveryGptType)
                : Loc.T("Windows recovery partition (MBR type 0x27)."));
        else
            Add(Loc.T("Partition type"), CheckLevel.Blocked, Loc.T("This is not a Windows recovery partition (its type is not the recovery type)."));

        // The partition table: the move rewrites it, and the entry is compared after the move.
        PartitionIdentity? identity = null;
        try
        {
            var layout = _loadLayout(target.DiskNumber);
            identity = layout.IdentityOf(target.PartitionNumber);
            if (identity.Value.Offset != target.Offset)
            {
                Add(Loc.T("Partition table"), CheckLevel.Blocked, Loc.T("The partition table does not match the partition list. Refresh the disks."));
                identity = null;
            }
            else
            {
                Add(Loc.T("Partition table"), CheckLevel.Ok, Loc.T("{0} entry: {1}.", layout.IsGpt ? "GPT" : "MBR", identity));
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException or IOException
                                       or UnauthorizedAccessException or Win32Exception)
        {
            Add(Loc.T("Partition table"), action == RecoveryAction.Move ? CheckLevel.Blocked : CheckLevel.Warning,
                Loc.T("The partition table could not be read: {0}", ex.Message));
        }

        // Windows RE: is it registered on this partition?
        var location = probe.Location;
        bool here = location?.IsOn(target.DiskNumber, target.PartitionNumber) == true;
        if (isWinPe)
            Add(Loc.T("WinPE"), action == RecoveryAction.Verify ? CheckLevel.Warning : CheckLevel.Blocked, action == RecoveryAction.Verify
                ? Loc.T("Running from WinPE: where the installed Windows has Windows RE registered cannot be checked here.")
                : WinPeMessage);
        else if (probe.ReagentMissing)
            Add(Loc.T("Windows RE"), action == RecoveryAction.Verify ? CheckLevel.Warning : CheckLevel.Blocked,
                Loc.T("reagentc.exe was not found, so Windows RE cannot be turned off and on again."));
        else if (here)
            Add(Loc.T("Windows RE"), CheckLevel.Ok, Loc.T("Enabled on this partition: {0}.", location!.Path));
        else if (location is not null)
            Add(Loc.T("Windows RE"), CheckLevel.Warning,
                Loc.T("Windows RE is registered on {0}, not on this partition, so this partition is not in use by it. {1}",
                    location, action == RecoveryAction.Verify ? "" : Loc.T("Its settings are left as they are.")));
        else
            Add(Loc.T("Windows RE"), CheckLevel.Warning,
                Loc.T("Windows RE is turned off (reagentc /info shows no location). {0}",
                    action == RecoveryAction.Verify ? "" : Loc.T("It is left turned off.")));

        // ReAgent.xml: read only, to save it and to see whether Windows is in the middle of something.
        if (probe.Config is { } config)
        {
            if (config.HasStagedImage)
                Add("ReAgent.xml", CheckLevel.Warning,
                    Loc.T("Windows has a staged Windows RE image (WinREStaged): it may not have finished updating Windows RE. Restarting Windows first is safer."));
            else
                Add("ReAgent.xml", CheckLevel.Ok,
                    Loc.T("WinreLocation \"{0}\"{1}.", config.WinreLocationPath ?? Loc.T("(empty)"),
                        config.WinreOffset is { } offset ? Loc.T(", offset {0}", offset) : ""));
        }
        else
        {
            Add("ReAgent.xml", CheckLevel.Warning, Loc.T("C:\\Windows\\System32\\Recovery\\ReAgent.xml could not be read."));
        }

        // The image files.
        if (probe.FolderError is { } folderError && probe.WimSize is null)
        {
            Add(Loc.T("Windows RE files"), CheckLevel.Warning, folderError switch
            {
                "NoVolume" => Loc.T("Windows has no volume on this partition, so its files cannot be looked at."),
                "DirectoryNotFoundException" => Loc.T("The partition has no \\Recovery\\WindowsRE folder."),
                _ => Loc.T("The \\Recovery\\WindowsRE folder could not be read ({0}).", folderError)
            });
            if (here && folderError == "DirectoryNotFoundException" && action == RecoveryAction.Move)
                Add(Loc.T("Windows RE image"), CheckLevel.Blocked,
                    Loc.T("Windows RE is registered here but its image is missing, so it could not be turned back on after the move."));
        }
        else if (probe.WimSize is { } wim)
        {
            Add(Loc.T("Windows RE files"), probe.SdiSize is null ? CheckLevel.Warning : CheckLevel.Ok,
                Loc.T("Winre.wim {0}{1}", ByteFormatter.Format(wim),
                    probe.SdiSize is { } sdi ? Loc.T(", boot.sdi {0}.", ByteFormatter.Format(sdi)) : Loc.T("; boot.sdi was not found.")));
        }
        else if (here && action == RecoveryAction.Move)
        {
            Add(Loc.T("Windows RE files"), CheckLevel.Blocked,
                Loc.T("Windows RE is registered here but Winre.wim is not on the partition, so it could not be turned back on after the move."));
        }
        else
        {
            Add(Loc.T("Windows RE files"), CheckLevel.Warning, Loc.T("Winre.wim is not on this partition."));
        }

        // reagentc /disable copies the image to the Windows drive.
        if (here && action != RecoveryAction.Verify)
        {
            long needed = (probe.WimSize ?? DefaultWimSize) + SystemDriveMargin;
            if (probe.SystemFree is not { } free)
                Add(Loc.T("Space on the Windows drive"), CheckLevel.Warning, Loc.T("The free space of the Windows drive could not be read."));
            else if (free < needed)
                Add(Loc.T("Space on the Windows drive"), CheckLevel.Blocked,
                    Loc.T("reagentc /disable copies the Windows RE image to the Windows drive: it needs {0} free and has {1}. Free some space first.",
                        ByteFormatter.Format(needed), ByteFormatter.Format(free)));
            else
                Add(Loc.T("Space on the Windows drive"), CheckLevel.Ok, Loc.T("{0} free; {1} needed.", ByteFormatter.Format(free), ByteFormatter.Format(needed)));
        }

        if (probe.BitLockerProtection == 1)
            Add("BitLocker", CheckLevel.Warning,
                Loc.T("BitLocker protects the Windows drive. Keep its recovery key at hand: Windows may ask for it after changes to the boot setup."));

        return new RecoveryPreflight(target, action, probe, identity, checks);
    }

    // ------------------------------------------------------------------ Move

    /// <param name="newOffset">Where the partition must start. The partition table is checked again right before writing.</param>
    public async Task<RecoveryWorkflowResult> MoveAsync(
        RecoveryPreflight preflight, long newOffset, bool simulation,
        Action<int, CloneStepState>? stepChanged, IProgress<string>? log, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(preflight);
        if (preflight.Action != RecoveryAction.Move || preflight.Blocked || preflight.Probe is not { } probe || preflight.Identity is not { } identity)
            throw new InvalidOperationException(Loc.T("The checks did not allow the move."));

        var target = preflight.Target;
        bool manage = preflight.WinReHere;   // only the partition Windows RE is registered on needs disable/enable
        var warnings = new List<string>();
        void Step(int index, CloneStepState state) => stepChanged?.Invoke(index, state);
        void Note(string line) { log?.Report(line); _fileLog.Log("Recovery partition: " + line.ReplaceLineEndings(" | ")); }

        Note($"Move recovery partition {target.PartitionNumber} of disk {target.DiskNumber} from {target.Offset:N0} to {newOffset:N0} bytes.");
        if (simulation)
        {
            Note("[simulation] Save reagentc /info, ReAgent.xml and bcdedit /export to a backup folder.");
            Note(manage ? "[simulation] reagentc /disable" : "[simulation] Windows RE is not registered here: its settings are not changed.");
            Note(probe.Letter is null
                ? $"[simulation] Add-PartitionAccessPath -DiskNumber {target.DiskNumber} -PartitionNumber {target.PartitionNumber} (first free letter of {string.Join(", ", TempLetters.Order.Take(4))}…)"
                : $"[simulation] The partition already has {probe.Letter}:.");
            Note($"[simulation] Raw copy of {target.Size:N0} bytes from offset {target.Offset:N0} to {newOffset:N0} on PhysicalDrive{target.DiskNumber}, then set the start of partition {target.PartitionNumber}.");
            if (manage) Note("[simulation] reagentc /enable (then /setreimage if it does not point to the moved partition)");
            Note("[simulation] Check the partition entry, file system, label, reagentc /info, the image files, dism /Get-WimInfo and Repair-Volume -Scan.");
            if (probe.Letter is null) Note("[simulation] Remove the temporary drive letter.");
            for (int i = 0; i < MoveSteps.Count; i++) Step(i, CloneStepState.Skipped);
            return new RecoveryWorkflowResult(true, true, Loc.T("Simulation: nothing was changed."), Loc.T("Simulation: nothing was changed."), [], null);
        }

        // 1. Save the settings
        Step(MoveBackup, CloneStepState.Running);
        string? backup = await BackupAsync(preflight, warnings, Note, ct);
        Step(MoveBackup, CloneStepState.Done);

        // 2. Turn off Windows RE
        if (manage)
        {
            Step(MoveDisable, CloneStepState.Running);
            if (await DisableAsync(target, Note, ct) is { } disableError)
            {
                Step(MoveDisable, CloneStepState.Failed);
                return new RecoveryWorkflowResult(false, true, Loc.T("Not moved: nothing was changed."),
                    Loc.T("Left as it was (reagentc /disable failed: {0}).", disableError), warnings, backup);
            }
            Step(MoveDisable, CloneStepState.Done);
        }
        else
        {
            Step(MoveDisable, CloneStepState.Skipped);
        }

        char? letter = probe.Letter;
        char? temporary = null;
        string partitionText;
        bool partitionOk = false;
        string winReText = manage ? "" : Loc.T("Not changed (Windows RE is not registered on this partition).");
        bool winReOk = !manage;

        try
        {
            // 3. Temporary drive letter (only for a hidden partition)
            if (letter is null)
            {
                Step(MoveLetter, CloneStepState.Running);
                temporary = await AssignLetterAsync(target, target.Offset, Note, ct);
                if (temporary is null)
                {
                    Step(MoveLetter, CloneStepState.Failed);
                    partitionText = Loc.T("Not moved: no drive letter could be given to it. Nothing was changed.");
                    if (manage) (winReOk, winReText) = await RestoreAsync(target, null, Note, ct);
                    return new RecoveryWorkflowResult(false, winReOk, partitionText, winReText, warnings, backup);
                }
                letter = temporary;
                Step(MoveLetter, CloneStepState.Done);
            }
            else
            {
                Note($"The partition already has {letter}:, which is kept.");
                Step(MoveLetter, CloneStepState.Skipped);
            }

            // 4. Move: the same code as "Move partition"
            Step(MoveCopy, CloneStepState.Running);
            using (Loc.English()) Note($"Moving the partition. {MovePartition.PowerLossWarning}");
            try
            {
                var request = new PartitionMoveRequest(target.DiskNumber, target.PartitionNumber, letter.Value, target.Offset, target.Size, newOffset);
                await Task.Run(() => _mover.Move(request, log), CancellationToken.None);   // cannot be canceled once started
                partitionOk = true;
                Step(MoveCopy, CloneStepState.Done);
            }
            catch (Exception ex)
            {
                Step(MoveCopy, CloneStepState.Failed);
                Note("The move failed: " + ex.Message);
                partitionText = ex is InvalidOperationException
                    ? Loc.T("Not moved: {0} Nothing was written.", ex.Message)
                    : Loc.T("FAILED: {0}", ex.Message);
                // The image is on the Windows drive since /disable, so Windows RE can be turned on again either way.
                if (manage) (winReOk, winReText) = await RestoreAsync(target, null, Note, ct);
                return new RecoveryWorkflowResult(false, winReOk, partitionText, winReText, warnings, backup);
            }
            partitionText = Loc.T("Moved to {0:N0} bytes ({1}).", newOffset, ByteFormatter.Format(newOffset));

            // 5. Turn Windows RE back on
            if (manage)
            {
                Step(MoveEnable, CloneStepState.Running);
                (winReOk, winReText) = await RestoreAsync(target, letter, Note, ct);
                Step(MoveEnable, winReOk ? CloneStepState.Done : CloneStepState.Failed);
            }
            else
            {
                Step(MoveEnable, CloneStepState.Skipped);
            }

            // 6. Verify
            Step(MoveVerify, CloneStepState.Running);
            int before = warnings.Count;
            // An MBR volume is known by its offset, so after the move Windows may have dropped the temporary letter.
            var (after, _) = await ProbeAsync(target.DiskNumber, target.PartitionNumber, ct);
            if (after is { Letter: null } && temporary is not null)
            {
                temporary = await AssignLetterAsync(target, newOffset, Note, ct);
                letter = temporary;
                (after, _) = await ProbeAsync(target.DiskNumber, target.PartitionNumber, ct);
            }
            await VerifyMoveAsync(target, identity, probe, after, newOffset, letter, manage && winReOk, warnings, Note, ct);
            Step(MoveVerify, warnings.Count == before ? CloneStepState.Done : CloneStepState.Failed);
        }
        finally
        {
            // 7. Remove the temporary letter, also after a failure. A partition that was hidden ends hidden, even if
            //    Windows gave it a letter of its own after the move.
            if (probe.Letter is null)
            {
                Step(MoveUnletter, CloneStepState.Running);
                bool hidden = await RemoveLettersAsync(target, Note, CancellationToken.None);
                if (!hidden)
                    warnings.Add(Loc.T("The temporary drive letter could not be removed. In PowerShell as administrator run: Remove-PartitionAccessPath -DiskNumber {0} -PartitionNumber {1} -AccessPath X:\\ (X = the letter the recovery partition has now).",
                        target.DiskNumber, target.PartitionNumber));
                Step(MoveUnletter, hidden ? CloneStepState.Done : CloneStepState.Failed);
            }
            else
            {
                Step(MoveUnletter, CloneStepState.Skipped);
            }
        }

        return new RecoveryWorkflowResult(partitionOk, winReOk, partitionText, winReText, warnings, backup);
    }

    // ------------------------------------------------------------------ Delete

    public async Task<RecoveryWorkflowResult> DeleteAsync(
        RecoveryPreflight preflight, bool simulation,
        Action<int, CloneStepState>? stepChanged, IProgress<string>? log, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(preflight);
        if (preflight.Action != RecoveryAction.Delete || preflight.Blocked)
            throw new InvalidOperationException(Loc.T("The checks did not allow the deletion."));

        var target = preflight.Target;
        bool manage = preflight.WinReHere;
        var warnings = new List<string>();
        void Step(int index, CloneStepState state) => stepChanged?.Invoke(index, state);
        void Note(string line) { log?.Report(line); _fileLog.Log("Recovery partition: " + line.ReplaceLineEndings(" | ")); }

        Note($"Delete recovery partition {target.PartitionNumber} of disk {target.DiskNumber} (starts at {target.Offset:N0} bytes).");
        if (simulation)
        {
            Note("[simulation] Save reagentc /info, ReAgent.xml and bcdedit /export to a backup folder.");
            if (manage) Note("[simulation] reagentc /disable");
            Note("[simulation] " + DeleteScript(target));
            if (manage) Note("[simulation] reagentc /enable (Windows RE then runs from the Windows drive)");
            for (int i = 0; i < DeleteSteps.Count; i++) Step(i, CloneStepState.Skipped);
            return new RecoveryWorkflowResult(true, true, Loc.T("Simulation: nothing was changed."), Loc.T("Simulation: nothing was changed."), [], null);
        }

        Step(DeleteBackup, CloneStepState.Running);
        string? backup = await BackupAsync(preflight, warnings, Note, ct);
        Step(DeleteBackup, CloneStepState.Done);

        if (manage)
        {
            Step(DeleteDisable, CloneStepState.Running);
            if (await DisableAsync(target, Note, ct) is { } disableError)
            {
                Step(DeleteDisable, CloneStepState.Failed);
                return new RecoveryWorkflowResult(false, true, Loc.T("Not deleted: nothing was changed."),
                    Loc.T("Left as it was (reagentc /disable failed: {0}).", disableError), warnings, backup);
            }
            Step(DeleteDisable, CloneStepState.Done);
        }
        else
        {
            Step(DeleteDisable, CloneStepState.Skipped);
        }

        Step(DeleteRemove, CloneStepState.Running);
        var deleted = await executor.ExecuteAsync(DeleteScript(target), ct);
        Report(deleted, Note);
        if (!deleted.Success)
        {
            Step(DeleteRemove, CloneStepState.Failed);
            var (ok, text) = manage
                ? await RestoreAsync(target, null, Note, ct)
                : (true, Loc.T("Not changed."));
            return new RecoveryWorkflowResult(false, ok, Loc.T("Not deleted: {0}", Describe(deleted)), text, warnings, backup);
        }
        Step(DeleteRemove, CloneStepState.Done);

        bool winReOk = true;
        string winReText = Loc.T("Not changed (Windows RE was not registered on this partition).");
        if (manage)
        {
            Step(DeleteEnable, CloneStepState.Running);
            await executor.ExecuteAsync(Reagent("/enable"), ct);
            var (after, _) = await ProbeWinReAsync(ct);
            if (after is { } location)
            {
                winReText = Say(() => Loc.T("Turned back on: it now runs from {0}.", location), Note);
            }
            else
            {
                winReOk = false;
                winReText = Say(() => Loc.T("Could not be turned back on. {0}", ManualEnable), Note);
            }
            Step(DeleteEnable, winReOk ? CloneStepState.Done : CloneStepState.Failed);
        }
        else
        {
            Step(DeleteEnable, CloneStepState.Skipped);
        }

        Step(DeleteVerify, CloneStepState.Running);
        try
        {
            if (_loadLayout(target.DiskNumber).Partitions.Any(p => p.Offset == target.Offset))
                warnings.Add(Loc.T("The partition table still has a partition at the old position. Refresh the disks and check it."));
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or Win32Exception)
        {
            warnings.Add(Loc.T("The partition table could not be read back: {0}", ex.Message));
        }
        Step(DeleteVerify, warnings.Count == 0 ? CloneStepState.Done : CloneStepState.Failed);

        return new RecoveryWorkflowResult(true, winReOk, "Deleted.", winReText, warnings, backup);
    }

    // ------------------------------------------------------------------ Steps

    private async Task<(RecoveryProbe? Probe, string Error)> ProbeAsync(int disk, int partition, CancellationToken ct)
    {
        var result = await executor.ExecuteAsync(RecoveryProbe.Script(disk, partition), ct);
        if (!result.Success) return (null, Describe(result));
        try { return (RecoveryProbe.Parse(result.Output), ""); }
        catch (FormatException ex) { return (null, ex.Message); }
    }

    /// <summary>Only <c>reagentc /info</c>: where Windows RE is now, or null when it is off.</summary>
    private async Task<(WinReLocation? Location, string Output)> ProbeWinReAsync(CancellationToken ct)
    {
        var result = await executor.ExecuteAsync(Reagent("/info"), ct);
        return (RecoveryProbe.ParseLocation(result.Output), result.Output);
    }

    /// <summary>Saves what is needed to put the settings back by hand. A failure here is a warning, never a stop.</summary>
    private async Task<string?> BackupAsync(RecoveryPreflight preflight, List<string> warnings, Action<string> note, CancellationToken ct)
    {
        if (backupRoot is null) return null;
        string folder = Path.Combine(backupRoot, $"WinRE-{DateTime.Now:yyyyMMdd-HHmmss}");
        try
        {
            Directory.CreateDirectory(folder);
            var probe = preflight.Probe!;
            File.WriteAllText(Path.Combine(folder, "reagentc-info.txt"), probe.ReagentOutput);
            if (probe.ReAgentXml is { } xml) File.WriteAllBytes(Path.Combine(folder, "ReAgent.xml"), xml);
            File.WriteAllLines(Path.Combine(folder, "partition.txt"),
            [
                $"Disk {preflight.Target.DiskNumber}, partition {preflight.Target.PartitionNumber}",
                $"Entry: {preflight.Identity?.ToString() ?? "(not read)"}",
                $"File system: {probe.FileSystem}, label: {probe.Label}",
                "Access paths: " + string.Join(", ", probe.AccessPaths),
                "Checks:",
                .. preflight.Checks.Select(c => $"  [{c.Level}] {c.Title}: {c.Detail}")
            ]);

            string bcd = Path.Combine(folder, "BCD-backup");
            var export = await executor.ExecuteAsync(Native("bcdedit.exe", $"/export '{bcd.Replace("'", "''")}'"), ct);
            if (!export.Success)
                warnings.Add(Loc.T("The boot store could not be exported (bcdedit /export): {0}", Describe(export)));
            note($"Settings saved in {folder}.");
            return folder;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            warnings.Add(Say(() => Loc.T("The Windows RE settings could not be saved: {0}", ex.Message), note));
            return null;
        }
    }

    /// <summary>Error text, or null when Windows RE is off afterwards (judged by reagentc /info, not by its exit code).</summary>
    private async Task<string?> DisableAsync(RecoveryTarget target, Action<string> note, CancellationToken ct)
    {
        var result = await executor.ExecuteAsync(Reagent("/disable"), ct);
        Report(result, note);
        var (location, _) = await ProbeWinReAsync(ct);
        if (location is null)
        {
            note("Windows RE is off; its image is kept on the Windows drive meanwhile.");
            return null;
        }
        return location.IsOn(target.DiskNumber, target.PartitionNumber)
            ? Loc.T("it is still enabled. {0}", Describe(result))
            : Loc.T("it is still enabled on {0}.", location);
    }

    /// <summary>
    /// Turns Windows RE back on and makes it point to the recovery partition when possible. With
    /// <paramref name="letter"/> (the partition is usable) and the image still on it, <c>/setreimage</c> is the fallback.
    /// </summary>
    private async Task<(bool Ok, string Text)> RestoreAsync(RecoveryTarget target, char? letter, Action<string> note, CancellationToken ct)
    {
        Report(await executor.ExecuteAsync(Reagent("/enable"), ct), note);
        var (location, _) = await ProbeWinReAsync(ct);
        if (location?.IsOn(target.DiskNumber, target.PartitionNumber) == true)
            return Done(() => Loc.T("Turned back on, on the recovery partition ({0}).", location.Path));

        // Not on the partition: point it there explicitly, if the image is still on the partition.
        if (letter is { } l)
        {
            var (probe, _) = await ProbeAsync(target.DiskNumber, target.PartitionNumber, ct);
            if (probe?.WimSize is not null)
            {
                note("reagentc /enable did not use the recovery partition; pointing Windows RE to it with /setreimage...");
                if (location is not null) Report(await executor.ExecuteAsync(Reagent("/disable"), ct), note);
                Report(await executor.ExecuteAsync(Reagent($"/setreimage /path {char.ToUpperInvariant(l)}:\\Recovery\\WindowsRE"), ct), note);
                Report(await executor.ExecuteAsync(Reagent("/enable"), ct), note);
                (location, _) = await ProbeWinReAsync(ct);
                if (location?.IsOn(target.DiskNumber, target.PartitionNumber) == true)
                    return Done(() => Loc.T("Turned back on, on the recovery partition ({0}).", location.Path));
            }
        }

        if (location is not null)
            return Done(() => Loc.T("Turned back on, but it runs from {0} instead of the recovery partition. It works from there; nothing else is needed.", location));

        note("Windows RE could not be turned back on.");
        return (false, Loc.T("NOT turned back on. {0} If it says the image was not found, see the \"Windows recovery partition\" section of the README.", ManualEnable));

        (bool, string) Done(Func<string> text) => (true, Say(text, note));
    }

    /// <summary>The first letter of <see cref="TempLetters.Order"/> that Windows accepts, or null when none does.</summary>
    private async Task<char?> AssignLetterAsync(RecoveryTarget target, long offset, Action<string> note, CancellationToken ct)
    {
        int tries = 0;
        foreach (char candidate in TempLetters.Candidates(_usedLetters()))
        {
            if (++tries > 6) break;
            var result = await executor.ExecuteAsync(
                $"$p = Get-Partition -DiskNumber {target.DiskNumber} -PartitionNumber {target.PartitionNumber}; " +
                $"if ($p.Offset -ne {offset}) {{ throw 'The partition is not where it was. Nothing was changed.' }}; " +
                $"Add-PartitionAccessPath -InputObject $p -AccessPath '{candidate}:\\'; exit 0", ct);
            if (result.Success)
            {
                note($"Temporary drive letter: {candidate}:.");
                return candidate;
            }
            using (Loc.English()) note($"{candidate}: could not be used ({Describe(result)}); trying the next letter.");
        }
        return null;
    }

    /// <summary>Removes every drive letter of the partition. True when it has none afterwards.</summary>
    private async Task<bool> RemoveLettersAsync(RecoveryTarget target, Action<string> note, CancellationToken ct)
    {
        var result = await executor.ExecuteAsync(
            $"$p = Get-Partition -DiskNumber {target.DiskNumber} -PartitionNumber {target.PartitionNumber}; " +
            "foreach ($a in @($p.AccessPaths)) { if ($a -match '^[A-Za-z]:\\\\$') { " +
            $"Remove-PartitionAccessPath -DiskNumber {target.DiskNumber} -PartitionNumber {target.PartitionNumber} -AccessPath $a; 'Removed ' + $a }} }}; exit 0",
            ct);
        Report(result, note);
        var (probe, _) = await ProbeAsync(target.DiskNumber, target.PartitionNumber, ct);
        return result.Success && probe is { Letter: null };
    }

    private async Task VerifyMoveAsync(
        RecoveryTarget target, PartitionIdentity before, RecoveryProbe original, RecoveryProbe? after, long newOffset,
        char? letter, bool winReOnPartition, List<string> warnings, Action<string> note, CancellationToken ct)
    {
        void Problem(Func<string> text) { warnings.Add(Say(text, line => note("Check failed: " + line))); }
        void Fine(string text) => note("✔ " + text);

        try
        {
            var now = _loadLayout(target.DiskNumber).IdentityOf(target.PartitionNumber);
            if (now.Offset != newOffset) Problem(() => Loc.T("The partition starts at {0:N0} bytes instead of {1:N0}.", now.Offset, newOffset));
            else if (!now.SameExceptOffset(before)) Problem(() => Loc.T("The partition entry changed: before {0}; now {1}.", before, now));
            else Fine($"Partition entry kept, now at {newOffset:N0} bytes: {now}.");
        }
        catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException or IOException
                                       or UnauthorizedAccessException or Win32Exception)
        {
            Problem(() => Loc.T("The partition table could not be read back: {0}", ex.Message));
        }

        if (after is null)
        {
            Problem(() => Loc.T("The partition could not be read after the move."));
            return;
        }
        if (!string.Equals(after.FileSystem, original.FileSystem, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(after.Label ?? "", original.Label ?? "", StringComparison.Ordinal))
            Problem(() => Loc.T("File system or label changed: was {0} \"{1}\", now {2} \"{3}\".", original.FileSystem, original.Label, after.FileSystem, after.Label));
        else
            Fine($"File system {after.FileSystem}, label \"{after.Label}\".");

        if (winReOnPartition)
        {
            if (after.Location?.IsOn(target.DiskNumber, target.PartitionNumber) == true)
            {
                Fine($"reagentc /info: {after.Location.Path}.");
                if (after.WimSize is null) Problem(() => Loc.T("Winre.wim is not on the partition although Windows RE points to it."));
                else if (after.SdiSize is null && original.SdiSize is not null) Problem(() => Loc.T("boot.sdi is no longer on the partition."));
                else Fine("Winre.wim is on the partition" + (after.SdiSize is null ? "." : ", with boot.sdi."));
            }
            if (after.Config is { HasStagedImage: true } && original.Config is not { HasStagedImage: true })
                Problem(() => Loc.T("ReAgent.xml now reports a staged Windows RE image (WinREStaged)."));
        }

        if (letter is not { } l) return;
        char d = char.ToUpperInvariant(l);

        if (after.WimSize is not null)
        {
            var dism = await executor.ExecuteAsync(
                Native("dism.exe", $"/English /Get-WimInfo /WimFile:{d}:\\Recovery\\WindowsRE\\Winre.wim /Index:1"), ct);
            if (dism.Success) Fine("DISM reads Winre.wim.");
            else Problem(() => Loc.T("DISM could not read Winre.wim: {0}", Describe(dism)));
        }

        var scan = await executor.ExecuteAsync(new CheckVolume(d).GenerateScript(), ct);
        if (scan.Success && scan.Output.Contains("NoErrorsFound", StringComparison.OrdinalIgnoreCase))
            Fine("File system check: no errors.");
        else
            Problem(() => Loc.T("The file system check did not report \"no errors\": {0}", Describe(scan)));
    }

    // ------------------------------------------------------------------ Scripts

    /// <summary>Checks that the partition is still at its offset, then deletes it with diskpart ("override": it is protected).</summary>
    public static string DeleteScript(RecoveryTarget target) =>
        $"$p = Get-Partition -DiskNumber {target.DiskNumber} -PartitionNumber {target.PartitionNumber}; " +
        $"if ($p.Offset -ne {target.Offset}) {{ throw 'Partition {target.PartitionNumber} of disk {target.DiskNumber} is not where it was. Nothing was changed.' }}; " +
        "if ($p.IsBoot -or $p.IsSystem) { throw 'This partition holds Windows or the boot files, so it is not touched.' }; " +
        WindowsCloneWorkflow.DiskPartScript($"select disk {target.DiskNumber}", $"select partition {target.PartitionNumber}", "delete partition override");

    /// <summary>reagentc with its output; the exit code is reagentc's.</summary>
    public static string Reagent(string arguments) =>
        Native("(Join-Path $env:SystemRoot 'System32\\reagentc.exe')", arguments);

    /// <summary>A native program whose messages (also on stderr) are kept as output instead of stopping the script.</summary>
    private static string Native(string program, string arguments) =>
        $"$ErrorActionPreference = 'Continue'; $o = & {program} {arguments} 2>&1 | Out-String; Write-Output $o; exit $LASTEXITCODE";

    private static void Report(CommandResult result, Action<string> note)
    {
        string text = (result.Output + "\n" + result.Error).Trim();
        if (text.Length > 0) note(text);
    }

    private static string Describe(CommandResult result)
    {
        string text = (string.IsNullOrWhiteSpace(result.Error) ? result.Output : result.Error).Trim();
        return text.Length == 0 ? Loc.T("exit code {0}", result.ExitCode) : text;
    }

    private static IReadOnlyCollection<char> DefaultUsedLetters() =>
        DriveInfo.GetDrives().Select(d => char.ToUpperInvariant(d.Name[0])).ToList();
}
