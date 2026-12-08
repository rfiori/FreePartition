using System.Buffers.Binary;
using System.Text;
using FreePartition.Core.Cloning;
using FreePartition.Core.Disks;
using FreePartition.Core.Operations;
using FreePartition.Core.Recovery;

namespace FreePartition.Tests;

public class RecoveryPartitionTests
{
    private const long MiB = 1L << 20;
    private const long GiB = 1L << 30;
    private const int Disk = 0, Number = 4;
    private const long Start = 263_539_654_656, Size = 1_610_612_736, Destination = 295_746_666_496;

    private static readonly Guid RecoveryType = new("DE94BBA4-06D1-4D40-A16A-BFD50179D6AC");
    private static readonly Guid UniqueId = new("6A1F7C2D-0B3E-4C5F-9D8A-112233445566");
    private const ulong Attributes = 0x8000000000000001;

    // Shaped like the file of an enabled Windows 11: ImageLocation repeats WinreLocation and nothing is staged.
    private const string ReAgentXml =
        "<?xml version='1.0' encoding='utf-8'?>\n\r\n<WindowsRE version=\"2.0\">\r\n  <WinreBCD id=\"{4bd8b6b5-1d1e-11ef-a1c6-a1b2c3d4e5f6}\"/>\r\n" +
        "  <WinreLocation path=\"\\Recovery\\WindowsRE\" id=\"0\" offset=\"263539654656\" guid=\"{11111111-2222-3333-4444-555555555555}\"/>\r\n" +
        "  <ImageLocation path=\"\\Recovery\\WindowsRE\" id=\"0\" offset=\"263539654656\" guid=\"{11111111-2222-3333-4444-555555555555}\"/>\r\n" +
        "  <InstallState state=\"1\"/>\r\n  <WinREStaged state=\"0\"/>\r\n  <ScheduledOperation state=\"4\"/>\r\n</WindowsRE>";

    // ---------- Fake Windows ----------

    /// <summary>Answers the workflow's scripts like Windows would, keeping the state the scripts change.</summary>
    private sealed class FakeWindows : ICommandExecutor
    {
        public long Offset = Start;
        public bool Enabled = true;
        public int? EnabledOnPartition = Number;   // null = the Windows drive (partition 3)
        public char? Letter;
        public bool Deleted;
        public bool DisableWorks = true, EnableWorks = true, EnableOnSystemDrive;
        public long SystemFree = 50 * GiB;
        public string GptType = "{de94bba4-06d1-4d40-a16a-bfd50179d6ac}";
        public HashSet<char> RefusedLetters = [];
        public List<string> Scripts { get; } = [];

        public string Info => Enabled
            ? "Windows RE status:         Enabled\r\nWindows RE location:       \\\\?\\GLOBALROOT\\device\\harddisk0\\partition" +
              (EnabledOnPartition ?? 3) + (EnabledOnPartition is null ? "\\Windows\\System32\\Recovery" : "\\Recovery\\WindowsRE") +
              "\r\nBoot Configuration Data (BCD) identifier: 4bd8b6b5-1d1e-11ef-a1c6-a1b2c3d4e5f6\r\n"
            : "Windows RE status:         Disabled\r\nWindows RE location:       \r\nBoot Configuration Data (BCD) identifier: 00000000-0000-0000-0000-000000000000\r\n";

        public Task<CommandResult> ExecuteAsync(string script, CancellationToken ct)
        {
            Scripts.Add(script);
            return Task.FromResult(Answer(script));
        }

        private CommandResult Answer(string script)
        {
            if (script.Contains("FP-OFFSET="))
                return Ok(Probe());
            if (script.Contains("reagentc.exe"))
            {
                if (script.Contains("/disable"))
                {
                    if (DisableWorks) Enabled = false;
                    return DisableWorks ? Ok("REAGENTC.EXE: Operation Successful.") : new CommandResult(2, "REAGENTC.EXE: failed", "");
                }
                if (script.Contains("/enable"))
                {
                    if (!EnableWorks) return new CommandResult(2, "REAGENTC.EXE: The Windows RE image was not found.", "");
                    Enabled = true;
                    EnabledOnPartition = EnableOnSystemDrive ? null : Number;
                    return Ok("REAGENTC.EXE: Operation Successful.");
                }
                if (script.Contains("/setreimage")) return Ok("REAGENTC.EXE: Operation Successful.");
                return Ok(Info);
            }
            if (script.Contains("Add-PartitionAccessPath"))
            {
                char letter = script[script.IndexOf(":\\'", StringComparison.Ordinal) - 1];
                if (RefusedLetters.Contains(letter)) return new CommandResult(1, "", "The access path is already in use.");
                Letter = letter;
                return Ok("");
            }
            if (script.Contains("Remove-PartitionAccessPath"))
            {
                Letter = null;
                return Ok("Removed");
            }
            if (script.Contains("delete partition override"))
            {
                Deleted = true;
                return Ok("DiskPart successfully deleted the selected partition.");
            }
            if (script.Contains("Repair-Volume")) return Ok("Result for Q: NoErrorsFound");
            return Ok("");   // bcdedit /export, dism
        }

        private string Probe()
        {
            var lines = new List<string>
            {
                $"FP-OFFSET={Offset}", $"FP-SIZE={Size}", $"FP-GPTTYPE={GptType}", "FP-MBRTYPE=",
                "FP-ACCESS=\\\\?\\Volume{0b5e1a32-1111-2222-3333-444455556666}\\"
            };
            if (Letter is { } l) lines.Add($"FP-ACCESS={l}:\\");
            lines.AddRange(["FP-FS=NTFS", "FP-LABEL=Windows RE tools", "FP-DIR=ok", "FP-FILE=Winre.wim|612368384", "FP-FILE=boot.sdi|3170304"]);
            lines.Add("FP-XML=" + Convert.ToBase64String(Encoding.UTF8.GetBytes(ReAgentXml)));
            lines.Add($"FP-SYSFREE={SystemFree}");
            lines.AddRange(["FP-REAGENTC-EXIT=0", "FP-REAGENTC-BEGIN", Info, "FP-REAGENTC-END"]);
            return string.Join("\r\n", lines);
        }

        private static CommandResult Ok(string output) => new(0, output, "");

        public int IndexOf(string text) => Scripts.FindIndex(s => s.Contains(text));
    }

    private sealed class FakeMover(FakeWindows windows, Exception? failure = null) : IPartitionMover
    {
        public List<PartitionMoveRequest> Requests { get; } = [];

        public void Move(PartitionMoveRequest request, IProgress<string>? progress)
        {
            Requests.Add(request);
            windows.Scripts.Add("MOVE");
            if (failure is not null) throw failure;
            windows.Offset = request.DestinationOffset;
        }
    }

    /// <summary>A GPT layout with the recovery partition at the fake's current offset (gone once it is deleted).</summary>
    private static DriveLayout Layout(FakeWindows windows)
    {
        var entries = new List<(long Offset, long Length, int Number, Guid Type, Guid Id, ulong Attributes)>
        {
            (1 * MiB, 500 * MiB, 1, new Guid("C12A7328-F81F-11D2-BA4B-00A0C93EC93B"), Guid.NewGuid(), 0),
            (Destination + Size, 200 * GiB, 5, new Guid("EBD0A0A2-B9E5-4433-87C0-68B6B72699C7"), Guid.NewGuid(), 0)
        };
        if (!windows.Deleted) entries.Add((windows.Offset, Size, Number, RecoveryType, UniqueId, Attributes));

        var buffer = new byte[48 + 144 * entries.Count];
        BinaryPrimitives.WriteUInt32LittleEndian(buffer, 1);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(4), (uint)entries.Count);
        BinaryPrimitives.WriteInt64LittleEndian(buffer.AsSpan(24), 34 * 512);
        BinaryPrimitives.WriteInt64LittleEndian(buffer.AsSpan(32), 512 * GiB - 67 * 512);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(40), 128);
        for (int i = 0; i < entries.Count; i++)
        {
            var e = entries[i];
            var entry = buffer.AsSpan(48 + i * 144, 144);
            BinaryPrimitives.WriteInt32LittleEndian(entry, 1);
            BinaryPrimitives.WriteInt64LittleEndian(entry[8..], e.Offset);
            BinaryPrimitives.WriteInt64LittleEndian(entry[16..], e.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(entry[24..], (uint)e.Number);
            e.Type.TryWriteBytes(entry[32..]);
            e.Id.TryWriteBytes(entry[48..]);
            BinaryPrimitives.WriteUInt64LittleEndian(entry[64..], e.Attributes);
        }
        return DriveLayout.Parse(buffer, 512 * GiB);
    }

    private static readonly RecoveryTarget Target = new(Disk, Number, Start, Size);

    private static RecoveryPartitionWorkflow Workflow(FakeWindows windows, IPartitionMover? mover = null, string? backupRoot = null) =>
        new(windows, mover ?? new FakeMover(windows), _ => Layout(windows), () => ['C', 'D'], backupRoot);

    private static async Task<(RecoveryWorkflowResult Result, List<(int Step, CloneStepState State)> Steps)> MoveAsync(
        FakeWindows windows, IPartitionMover? mover = null, bool simulation = false, string? backupRoot = null)
    {
        var workflow = Workflow(windows, mover, backupRoot);
        var preflight = await workflow.CheckAsync(Target, RecoveryAction.Move, CancellationToken.None);
        Assert.False(preflight.Blocked, string.Join("\n", preflight.Checks.Select(c => $"{c.Level} {c.Title}: {c.Detail}")));
        var steps = new List<(int, CloneStepState)>();
        var result = await workflow.MoveAsync(preflight, Destination, simulation, (i, s) => steps.Add((i, s)), null, CancellationToken.None);
        return (result, steps);
    }

    // ---------- Parsing ----------

    [Fact]
    public async Task Probe_ReadsThePartitionAndWhereWindowsReIs()
    {
        var windows = new FakeWindows();
        var probe = RecoveryProbe.Parse((await windows.ExecuteAsync(RecoveryProbe.Script(Disk, Number), default)).Output);

        Assert.Equal(Start, probe.Offset);
        Assert.Equal(Size, probe.Size);
        Assert.True(probe.IsRecoveryType);
        Assert.Null(probe.Letter);
        Assert.Equal("Windows RE tools", probe.Label);
        Assert.Equal(612368384, probe.WimSize);
        Assert.Equal(3170304, probe.SdiSize);
        Assert.Null(probe.FolderError);
        Assert.True(probe.Location!.IsOn(0, 4));
        Assert.Equal("\\Recovery\\WindowsRE", probe.Config!.WinreLocationPath);
        Assert.Equal("263539654656", probe.Config.WinreOffset);
        Assert.False(probe.Config.HasStagedImage);
    }

    [Theory]
    [InlineData("Status do Windows RE:      Desabilitado\r\nLocal do Windows RE:\r\n")]
    [InlineData("")]
    public void ParseLocation_IsNullWhenWindowsReIsOff(string output) =>
        Assert.Null(RecoveryProbe.ParseLocation(output));

    [Fact]
    public void ParseLocation_DoesNotDependOnTheLanguage()
    {
        var location = RecoveryProbe.ParseLocation(
            "Status do Windows RE:      Habilitado\r\nLocal do Windows RE:       \\\\?\\GLOBALROOT\\device\\harddisk1\\partition5\\Recovery\\WindowsRE\r\n");

        Assert.Equal(1, location!.Disk);
        Assert.Equal(5, location.Partition);
        Assert.EndsWith("\\Recovery\\WindowsRE", location.Path);
    }

    [Fact]
    public void ReAgentConfig_SeesAStagedImage_OnlyThroughWinREStaged()
    {
        // The real file starts with a UTF-8 BOM.
        byte[] normal = [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes(ReAgentXml)];
        var config = ReAgentConfig.Parse(normal);
        Assert.False(config.HasStagedImage);   // ImageLocation = WinreLocation is the normal state
        Assert.Equal("\\Recovery\\WindowsRE", config.ImageLocationPath);
        Assert.Equal("{4bd8b6b5-1d1e-11ef-a1c6-a1b2c3d4e5f6}", config.WinreBcdId);

        string staged = ReAgentXml.Replace("<WinREStaged state=\"0\"/>", "<WinREStaged state=\"1\"/>");
        Assert.True(ReAgentConfig.Parse(Encoding.UTF8.GetBytes(staged)).HasStagedImage);
        Assert.Throws<FormatException>(() => ReAgentConfig.Parse(Encoding.UTF8.GetBytes("<Other/>")));
    }

    [Fact]
    public void Probe_ReadsTheOutputOfANonElevatedRun()
    {
        // As Windows PowerShell 5.1 printed it on a real PC without elevation: the folder cannot be listed, but the
        // image can still be seen, and reagentc refuses to run.
        var probe = RecoveryProbe.Parse(
            "FP-OFFSET=214957031424\r\nFP-SIZE=977272832\r\nFP-GPTTYPE={de94bba4-06d1-4d40-a16a-bfd50179d6ac}\r\nFP-MBRTYPE=\r\n" +
            "FP-ACCESS=\\\\?\\Volume{5cc0112c-0000-0000-0000-000000000000}\\\r\nFP-FS=NTFS\r\nFP-LABEL=Recovery\r\n" +
            "FP-DIR=UnauthorizedAccessException\r\nFP-FILE=Winre.wim|799484308\r\nFP-SYSFREE=11763056640\r\nFP-REAGENTC-EXIT=5\r\n" +
            "FP-REAGENTC-BEGIN\r\nREAGENTC.EXE: falha na operação: 5\r\nEste comando só pode ser executado de um prompt de comandos com privilégios elevados.\r\nFP-REAGENTC-END\r\n");

        Assert.True(probe.IsRecoveryType);
        Assert.Equal("UnauthorizedAccessException", probe.FolderError);
        Assert.Equal(799484308, probe.WimSize);
        Assert.Null(probe.SdiSize);
        Assert.Null(probe.Location);
        Assert.False(probe.ReagentMissing);
    }

    [Fact]
    public void MbrRecoveryType_IsRecognized()
    {
        var probe = RecoveryProbe.Parse("FP-OFFSET=1048576\nFP-SIZE=524288000\nFP-GPTTYPE=\nFP-MBRTYPE=39\n");
        Assert.True(probe.IsRecoveryType);
        Assert.False(RecoveryProbe.Parse("FP-OFFSET=1048576\nFP-MBRTYPE=7\n").IsRecoveryType);
    }

    // ---------- Temporary letter ----------

    [Fact]
    public void TempLetters_StartAtQ_GoDownToD_ThenRToZ()
    {
        Assert.Equal("QPONMLKJIHGFEDRSTUVWXYZ", new string([.. TempLetters.Order]));
        Assert.Equal("PONMLKJIHGFERSTUVWXYZ", new string([.. TempLetters.Candidates(['q', 'C', 'D'])]));
    }

    // ---------- Partition entry ----------

    [Fact]
    public void IdentityOf_ReadsTheGptEntry_AndAMoveOnlyChangesTheOffset()
    {
        var windows = new FakeWindows();
        var before = Layout(windows).IdentityOf(Number);
        windows.Offset = Destination;
        var after = Layout(windows).IdentityOf(Number);

        Assert.Equal(RecoveryType, before.Type);
        Assert.Equal(UniqueId, before.Id);
        Assert.Equal(Attributes, before.Attributes);
        Assert.Equal(Destination, after.Offset);
        Assert.True(after.SameExceptOffset(before));
        Assert.False((after with { Attributes = 0 }).SameExceptOffset(before));
    }

    // ---------- Checks ----------

    [Fact]
    public async Task Check_RefusesAPartitionThatIsNotOfTheRecoveryType()
    {
        var windows = new FakeWindows { GptType = "{ebd0a0a2-b9e5-4433-87c0-68b6b72699c7}" };
        var preflight = await Workflow(windows).CheckAsync(Target, RecoveryAction.Move, default);

        Assert.True(preflight.Blocked);
        Assert.Contains(preflight.Checks, c => c is { Title: "Partition type", Level: CheckLevel.Blocked });
    }

    [Fact]
    public async Task Check_RefusesWhenTheWindowsDriveHasNoRoomForTheImage()
    {
        var windows = new FakeWindows { SystemFree = 100 * MiB };
        var preflight = await Workflow(windows).CheckAsync(Target, RecoveryAction.Move, default);

        Assert.True(preflight.Blocked);
        Assert.Contains(preflight.Checks, c => c is { Title: "Space on the Windows drive", Level: CheckLevel.Blocked });
    }

    [Theory]
    [InlineData(RecoveryAction.Move, true)]
    [InlineData(RecoveryAction.Delete, true)]
    [InlineData(RecoveryAction.Verify, false)]
    public async Task Check_InWinPe_OnlyAllowsVerifying(RecoveryAction action, bool blocked)
    {
        var windows = new FakeWindows();
        var workflow = new RecoveryPartitionWorkflow(windows, loadLayout: _ => Layout(windows), isWinPe: true);
        var preflight = await workflow.CheckAsync(Target, action, default);

        Assert.Equal(blocked, preflight.Blocked);
        Assert.Contains(preflight.Checks, c => c.Title == "WinPE");
    }

    [Fact]
    public async Task Check_RefusesAPartitionThatMovedSinceTheListWasRead()
    {
        var windows = new FakeWindows { Offset = Start + MiB };
        Assert.True((await Workflow(windows).CheckAsync(Target, RecoveryAction.Move, default)).Blocked);
    }

    [Fact]
    public async Task Verify_ChangesNothing()
    {
        var windows = new FakeWindows();
        var preflight = await Workflow(windows).CheckAsync(Target, RecoveryAction.Verify, default);

        Assert.True(preflight.WinReHere);
        Assert.All(windows.Scripts, s => Assert.DoesNotContain("/disable", s));
        Assert.All(windows.Scripts, s => Assert.DoesNotContain("Add-PartitionAccessPath", s));
    }

    // ---------- Move ----------

    [Fact]
    public async Task Move_TurnsWindowsReOff_MovesWithATemporaryLetter_AndTurnsItBackOn()
    {
        var windows = new FakeWindows();
        var mover = new FakeMover(windows);
        string backupRoot = Path.Combine(Path.GetTempPath(), "fp-winre-" + Guid.NewGuid().ToString("N"));
        RecoveryWorkflowResult result;
        List<(int Step, CloneStepState State)> steps;
        try
        {
            (result, steps) = await MoveAsync(windows, mover, backupRoot: backupRoot);
            Assert.NotNull(result.BackupFolder);
            Assert.True(File.Exists(Path.Combine(result.BackupFolder, "ReAgent.xml")));
            Assert.True(File.Exists(Path.Combine(result.BackupFolder, "reagentc-info.txt")));
            Assert.Contains(UniqueId.ToString(), File.ReadAllText(Path.Combine(result.BackupFolder, "partition.txt")));
        }
        finally
        {
            if (Directory.Exists(backupRoot)) Directory.Delete(backupRoot, recursive: true);
        }

        Assert.True(result.Success, result.Message);
        var request = Assert.Single(mover.Requests);
        Assert.Equal(new PartitionMoveRequest(Disk, Number, 'Q', Start, Size, Destination), request);

        int disable = windows.IndexOf("/disable"), letter = windows.IndexOf("Add-PartitionAccessPath"),
            move = windows.IndexOf("MOVE"), enable = windows.IndexOf("/enable"), unletter = windows.IndexOf("Remove-PartitionAccessPath");
        Assert.True(disable < letter && letter < move && move < enable && enable < unletter,
            $"order: disable {disable}, letter {letter}, move {move}, enable {enable}, unletter {unletter}");

        Assert.True(windows.Enabled);
        Assert.Equal(Number, windows.EnabledOnPartition);
        Assert.Null(windows.Letter);   // hidden again
        Assert.Contains(windows.Scripts, s => s.Contains("bcdedit.exe") && s.Contains("/export"));
        Assert.Contains(windows.Scripts, s => s.Contains("dism.exe") && s.Contains("Q:\\Recovery\\WindowsRE\\Winre.wim"));
        Assert.DoesNotContain(steps, s => s.State == CloneStepState.Failed);
    }

    [Fact]
    public async Task Move_TriesTheNextLetterWhenOneIsRefused()
    {
        var windows = new FakeWindows { RefusedLetters = ['Q'] };
        var mover = new FakeMover(windows);
        await MoveAsync(windows, mover);

        Assert.Equal('P', Assert.Single(mover.Requests).Drive);
    }

    [Fact]
    public async Task Move_StopsBeforeTouchingTheDisk_WhenWindowsReCannotBeTurnedOff()
    {
        var windows = new FakeWindows { DisableWorks = false };
        var mover = new FakeMover(windows);
        var (result, _) = await MoveAsync(windows, mover);

        Assert.False(result.PartitionOk);
        Assert.Empty(mover.Requests);
        Assert.Equal(-1, windows.IndexOf("Add-PartitionAccessPath"));
        Assert.Contains("nothing was changed", result.PartitionText);
    }

    [Fact]
    public async Task Move_FailedCopy_StillTurnsWindowsReOnAndHidesThePartition()
    {
        var windows = new FakeWindows();
        var (result, steps) = await MoveAsync(windows, new FakeMover(windows, new IOException("The copy stopped half way.")));

        Assert.False(result.PartitionOk);
        Assert.Contains("FAILED", result.PartitionText);
        Assert.True(windows.Enabled);
        Assert.Null(windows.Letter);
        Assert.Contains(steps, s => s == (3, CloneStepState.Failed));
    }

    [Fact]
    public async Task Move_ReportsWindowsReAsPending_WhenItCannotBeTurnedBackOn()
    {
        var windows = new FakeWindows { EnableWorks = false };
        var (result, _) = await MoveAsync(windows);

        Assert.True(result.PartitionOk);
        Assert.False(result.WinReOk);
        Assert.False(result.Success);
        Assert.Contains("reagentc /enable", result.WinReText);
        Assert.Contains(windows.Scripts, s => s.Contains("/setreimage /path Q:\\Recovery\\WindowsRE"));   // the fallback was tried
    }

    [Fact]
    public async Task Move_LeavesTheSettingsAlone_WhenWindowsReIsElsewhere()
    {
        var windows = new FakeWindows { EnabledOnPartition = null };
        var (result, _) = await MoveAsync(windows);

        Assert.True(result.PartitionOk);
        Assert.True(result.WinReOk);
        Assert.Equal(-1, windows.IndexOf("/disable"));
        Assert.Equal(-1, windows.IndexOf("/enable"));
    }

    [Fact]
    public async Task Move_InSimulation_WritesNothing()
    {
        var windows = new FakeWindows();
        var mover = new FakeMover(windows);
        var (result, steps) = await MoveAsync(windows, mover, simulation: true);

        Assert.Empty(mover.Requests);
        Assert.Equal(-1, windows.IndexOf("/disable"));
        Assert.Equal(-1, windows.IndexOf("Add-PartitionAccessPath"));
        Assert.All(steps, s => Assert.Equal(CloneStepState.Skipped, s.State));
        Assert.Contains("Simulation", result.PartitionText);
    }

    // ---------- Delete ----------

    [Fact]
    public async Task Delete_TurnsWindowsReOff_Deletes_AndTurnsItOnFromTheWindowsDrive()
    {
        var windows = new FakeWindows { EnableOnSystemDrive = true };
        var workflow = Workflow(windows);
        var preflight = await workflow.CheckAsync(Target, RecoveryAction.Delete, default);
        var result = await workflow.DeleteAsync(preflight, false, null, null, default);

        Assert.True(result.Success, result.Message);
        Assert.True(windows.Deleted);
        Assert.True(windows.IndexOf("/disable") < windows.IndexOf("delete partition override"));
        Assert.True(windows.IndexOf("delete partition override") < windows.IndexOf("/enable"));
        Assert.Contains("partition3", result.WinReText);
    }

    [Fact]
    public void DeleteScript_ChecksTheOffsetBeforeDeleting()
    {
        string script = RecoveryPartitionWorkflow.DeleteScript(Target);

        Assert.True(script.IndexOf($"-ne {Start}", StringComparison.Ordinal) < script.IndexOf("diskpart", StringComparison.Ordinal));
        Assert.Contains("select partition 4", script);
        Assert.Contains("delete partition override", script);
    }
}
