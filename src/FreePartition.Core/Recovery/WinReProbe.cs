using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using FreePartition.Core.Localization;

namespace FreePartition.Core.Recovery;

/// <summary>Where <c>reagentc /info</c> says Windows RE is: disk and partition number, and the folder inside it.</summary>
public sealed record WinReLocation(int Disk, int Partition, string Path)
{
    public bool IsOn(int disk, int partition) => Disk == disk && Partition == partition;

    public override string ToString() => $"disk {Disk}, partition {Partition} ({Path})";
}

/// <summary>The parts of <c>C:\Windows\System32\Recovery\ReAgent.xml</c> the workflow looks at. Read only, never written.</summary>
public sealed record ReAgentConfig(
    string? WinreLocationPath, string? WinreOffset, string? ImageLocationPath, string? WinreBcdId, string? StagedState = null)
{
    /// <summary>
    /// <c>&lt;WinREStaged state="1"/&gt;</c>: Windows has staged a recovery image and not finished an operation of its own
    /// on it (for example an update), so the location may still change. ImageLocation alone says nothing: on an enabled
    /// Windows RE it normally repeats WinreLocation.
    /// </summary>
    public bool HasStagedImage => StagedState is { } state && state != "0";

    /// <exception cref="FormatException">Not a ReAgent.xml file.</exception>
    public static ReAgentConfig Parse(byte[] xml)
    {
        XDocument document;
        try
        {
            using var stream = new MemoryStream(xml);
            document = XDocument.Load(stream);
        }
        catch (System.Xml.XmlException ex)
        {
            throw new FormatException("ReAgent.xml could not be read: " + ex.Message, ex);
        }

        var root = document.Root;
        if (root is null || root.Name.LocalName != "WindowsRE")
            throw new FormatException("ReAgent.xml does not describe Windows RE.");

        static string? Attribute(XElement? element, string name) =>
            element?.Attribute(name)?.Value is { Length: > 0 } value ? value : null;

        var winre = root.Element("WinreLocation");
        return new ReAgentConfig(
            Attribute(winre, "path"),
            Attribute(winre, "offset"),
            Attribute(root.Element("ImageLocation"), "path"),
            Attribute(root.Element("WinreBCD"), "id"),
            Attribute(root.Element("WinREStaged"), "state"));
    }
}

/// <summary>
/// What the read-only probe found about a recovery partition and the Windows RE settings. Only values that do not depend
/// on the language of Windows are used: numbers, GUIDs, paths and the XML file, never the text of reagentc.
/// </summary>
public sealed partial record RecoveryProbe(
    long Offset,
    long Size,
    string? GptType,
    int? MbrType,
    IReadOnlyList<string> AccessPaths,
    string? FileSystem,
    string? Label,
    string? FolderError,      // why \Recovery\WindowsRE could not be listed (AccessDenied, NotFound...), null when it could
    long? WimSize,            // Winre.wim on the partition
    long? SdiSize,            // boot.sdi on the partition
    long? SystemWimSize,      // Winre.wim in C:\Windows\System32\Recovery (where reagentc /disable leaves it)
    byte[]? ReAgentXml,
    long? SystemFree,         // free space on the Windows drive
    int? BitLockerProtection, // Win32_EncryptableVolume.ProtectionStatus of the Windows drive (1 = on)
    bool ReagentMissing,
    string ReagentOutput)
{
    public const string RecoveryGptType = "de94bba4-06d1-4d40-a16a-bfd50179d6ac";
    public const int RecoveryMbrType = 0x27;

    public bool IsRecoveryType =>
        GptType?.Trim('{', '}').Equals(RecoveryGptType, StringComparison.OrdinalIgnoreCase) == true || MbrType == RecoveryMbrType;

    /// <summary>The partition's drive letter, if it has one.</summary>
    public char? Letter => AccessPaths.Select(p => p.Trim()).FirstOrDefault(p => LetterPath().IsMatch(p)) is { } path
        ? char.ToUpperInvariant(path[0]) : null;

    /// <summary>Where Windows RE is registered, or null when it is disabled (or reagentc could not run).</summary>
    public WinReLocation? Location => ParseLocation(ReagentOutput);

    public ReAgentConfig? Config
    {
        get
        {
            if (ReAgentXml is null) return null;
            try { return ReAgentConfig.Parse(ReAgentXml); }
            catch (FormatException) { return null; }
        }
    }

    /// <summary>
    /// The location line of <c>reagentc /info</c>: <c>\\?\GLOBALROOT\device\harddisk0\partition4\Recovery\WindowsRE</c>.
    /// Its label is translated, but the path is not; when Windows RE is disabled the path is empty.
    /// </summary>
    public static WinReLocation? ParseLocation(string reagentOutput)
    {
        var match = LocationRegex().Match(reagentOutput ?? "");
        if (!match.Success) return null;
        return new WinReLocation(
            int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture),
            int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture),
            match.Value.Trim());
    }

    /// <summary>Reads the <c>FP-KEY=value</c> lines of <see cref="Script"/>.</summary>
    /// <exception cref="FormatException">The output is not the probe's.</exception>
    public static RecoveryProbe Parse(string output)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        var access = new List<string>();
        var reagent = new System.Text.StringBuilder();
        long? wim = null, sdi = null;
        bool inReagent = false;

        foreach (var raw in (output ?? "").Split('\n'))
        {
            string line = raw.TrimEnd('\r');
            if (line == "FP-REAGENTC-BEGIN") { inReagent = true; continue; }
            if (line == "FP-REAGENTC-END") { inReagent = false; continue; }
            if (inReagent) { reagent.AppendLine(line); continue; }
            if (!line.StartsWith("FP-", StringComparison.Ordinal)) continue;

            int equals = line.IndexOf('=');
            if (equals < 0) continue;
            string key = line[3..equals], value = line[(equals + 1)..].Trim();
            switch (key)
            {
                case "ACCESS": if (value.Length > 0) access.Add(value); break;
                case "FILE":
                    var parts = value.Split('|');
                    if (parts.Length == 2 && long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out long length))
                    {
                        if (parts[0].Equals("Winre.wim", StringComparison.OrdinalIgnoreCase)) wim = length;
                        else if (parts[0].Equals("boot.sdi", StringComparison.OrdinalIgnoreCase)) sdi = length;
                    }
                    break;
                default: values[key] = value; break;
            }
        }

        if (!values.TryGetValue("OFFSET", out var offsetText) || !long.TryParse(offsetText, NumberStyles.None, CultureInfo.InvariantCulture, out long offset))
            throw new FormatException(Loc.T("The partition could not be read."));

        long? Number(string key) =>
            values.TryGetValue(key, out var text) && long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out long n) ? n : null;
        string? Text(string key) => values.TryGetValue(key, out var text) && text.Length > 0 ? text : null;

        byte[]? xml = null;
        if (Text("XML") is { } base64)
        {
            try { xml = Convert.FromBase64String(base64); }
            catch (FormatException) { xml = null; }
        }

        return new RecoveryProbe(
            offset,
            Number("SIZE") ?? 0,
            Text("GPTTYPE"),
            Number("MBRTYPE") is { } mbr and > 0 ? (int)mbr : null,
            access,
            Text("FS"),
            values.TryGetValue("LABEL", out var label) ? label : null,
            Text("DIR") is { } dir && dir != "ok" ? dir : null,
            wim,
            sdi,
            Number("SYSWIM"),
            xml,
            Number("SYSFREE"),
            Number("BITLOCKER") is { } bitlocker ? (int)bitlocker : null,
            Text("REAGENTC-EXIT") == "missing",
            reagent.ToString());
    }

    /// <summary>
    /// Read-only PowerShell that prints what <see cref="Parse"/> reads. The files of the partition are looked for through its
    /// drive letter or, without one, its volume GUID path, so nothing has to be assigned to look.
    /// </summary>
    public static string Script(int disk, int partition) =>
        "$ErrorActionPreference = 'Continue'; " +
        $"$p = Get-Partition -DiskNumber {disk} -PartitionNumber {partition} -ErrorAction Stop; " +
        "'FP-OFFSET=' + $p.Offset; 'FP-SIZE=' + $p.Size; 'FP-GPTTYPE=' + $p.GptType; 'FP-MBRTYPE=' + $p.MbrType; " +
        "foreach ($a in $p.AccessPaths) { 'FP-ACCESS=' + $a }; " +
        "$v = $null; try { $v = $p | Get-Volume -ErrorAction Stop } catch { }; " +
        "if ($v) { 'FP-FS=' + $v.FileSystem; 'FP-LABEL=' + $v.FileSystemLabel }; " +
        "$root = $p.AccessPaths | Where-Object { $_ -match '^[A-Za-z]:\\\\$' } | Select-Object -First 1; " +
        "if (-not $root) { $root = $p.AccessPaths | Where-Object { $_ -like '\\\\?\\Volume{*' } | Select-Object -First 1 }; " +
        "if ($root) { if (-not $root.EndsWith('\\')) { $root += '\\' }; $dir = $root + 'Recovery\\WindowsRE'; " +
        "try { $null = [IO.Directory]::GetFiles($dir); 'FP-DIR=ok' } " +
        "catch { $e = $_.Exception; if ($e.InnerException) { $e = $e.InnerException }; 'FP-DIR=' + $e.GetType().Name }; " +
        "foreach ($f in 'Winre.wim', 'boot.sdi') { $i = New-Object IO.FileInfo ($dir + '\\' + $f); if ($i.Exists) { 'FP-FILE=' + $f + '|' + $i.Length } } } " +
        "else { 'FP-DIR=NoVolume' }; " +
        "$sys = Join-Path $env:SystemRoot 'System32\\Recovery'; " +
        "$i = New-Object IO.FileInfo (Join-Path $sys 'Winre.wim'); if ($i.Exists) { 'FP-SYSWIM=' + $i.Length }; " +
        "$x = Join-Path $sys 'ReAgent.xml'; " +
        "if (Test-Path -LiteralPath $x) { try { 'FP-XML=' + [Convert]::ToBase64String([IO.File]::ReadAllBytes($x)) } catch { } }; " +
        "$c = Get-Volume -DriveLetter $env:SystemDrive.Substring(0, 1) -ErrorAction SilentlyContinue; if ($c) { 'FP-SYSFREE=' + $c.SizeRemaining }; " +
        "try { $b = Get-CimInstance -Namespace 'root\\cimv2\\Security\\MicrosoftVolumeEncryption' -ClassName Win32_EncryptableVolume " +
        "-Filter (\"DriveLetter='\" + $env:SystemDrive + \"'\") -ErrorAction Stop; if ($b) { 'FP-BITLOCKER=' + $b.ProtectionStatus } } catch { }; " +
        "$re = Join-Path $env:SystemRoot 'System32\\reagentc.exe'; " +
        "if (Test-Path -LiteralPath $re) { $o = & $re /info 2>&1 | Out-String; 'FP-REAGENTC-EXIT=' + $LASTEXITCODE; 'FP-REAGENTC-BEGIN'; $o; 'FP-REAGENTC-END' } " +
        "else { 'FP-REAGENTC-EXIT=missing' }; exit 0";

    [GeneratedRegex(@"\\\\\?\\GLOBALROOT\\device\\harddisk(\d+)\\partition(\d+)(\\[^\r\n]*)?", RegexOptions.IgnoreCase)]
    private static partial Regex LocationRegex();

    [GeneratedRegex(@"^[A-Za-z]:\\$")]
    private static partial Regex LetterPath();
}

/// <summary>The temporary drive letter given to a hidden recovery partition while it is moved.</summary>
public static class TempLetters
{
    /// <summary>
    /// Q down to D first, then R up to Z last: mapped network drives and card readers usually take the last letters,
    /// and an elevated process does not see the user's network drives, so those are the ones most likely to clash.
    /// </summary>
    public static IReadOnlyList<char> Order { get; } =
        [.. Enumerable.Range(0, 'Q' - 'D' + 1).Select(i => (char)('Q' - i)), .. Enumerable.Range('R', 'Z' - 'R' + 1).Select(i => (char)i)];

    /// <summary>The letters to try, in order, leaving out those in use.</summary>
    public static IReadOnlyList<char> Candidates(IEnumerable<char> used)
    {
        var taken = used.Select(char.ToUpperInvariant).ToHashSet();
        return Order.Where(c => !taken.Contains(c)).ToList();
    }
}
