using System.Management;

namespace FreePartition.Core.Disks;

/// <summary>
/// Lists disks, partitions and volumes using WMI (read-only).
/// Changes (create/resize/format) go through the operation queue and PowerShell.
/// </summary>
public static class DiskService
{
    public static IReadOnlyList<DiskInfo> ListDisks()
    {
        var result = new List<DiskInfo>();
        var volumesByPartition = MapVolumes(out var volumesByLetter);
        var volumesByGuid = MapVolumesByGuid();
        var files = FindSystemFiles();
        var ssdDisks = FindSsdDisks();
        var styles = FindPartitionStyles(out var offlineDisks);

        using var diskSearcher = new ManagementObjectSearcher("SELECT * FROM Win32_DiskDrive");
        foreach (var obj in diskSearcher.Get())
        {
            using var disk = (ManagementObject)obj;

            int index = Convert.ToInt32(disk["Index"] ?? 0);
            var partitions = ListPartitions(index, offlineDisks.Contains(index), volumesByPartition, volumesByLetter, volumesByGuid, files, out var reserved);

            // The Storage stack knows the real style (an initialized disk can have no partitions);
            // without it, infer from the partitions: Win32_DiskPartition.Type starts with "GPT:" on GPT disks.
            string style = styles.TryGetValue(index, out var known) ? known
                : partitions.Count == 0
                    ? "Uninitialized"
                    : partitions.Any(p => p.Type.StartsWith("GPT", StringComparison.OrdinalIgnoreCase)) ? "GPT" : "MBR";

            result.Add(new DiskInfo(
                Index: index,
                Model: Text(disk["Model"]) ?? "Unknown disk",
                Size: Number(disk["Size"]),
                MediaType: Text(disk["MediaType"]),
                Interface: Text(disk["InterfaceType"]),
                Status: Text(disk["Status"]),
                PartitionStyle: style,
                Partitions: partitions,
                IsSsd: ssdDisks.Contains(index),
                Reserved: reserved,
                IsOffline: offlineDisks.Contains(index)));
        }

        return result.OrderBy(d => d.Index).ToList();
    }

    // Direct queries (DiskIndex / Win32_LogicalDiskToPartition) instead of ASSOCIATORS OF,
    // which fails with "Not found" on some systems because of DeviceID escaping.
    private static List<PartitionInfo> ListPartitions(
        int diskIndex, bool diskOffline, Dictionary<string, List<LogicalVolumeInfo>> volumesByPartition,
        Dictionary<string, LogicalVolumeInfo> volumesByLetter,
        Dictionary<string, LogicalVolumeInfo> volumesByGuid, SystemFiles files,
        out IReadOnlyList<ReservedRange> reserved)
    {
        var list = new List<PartitionInfo>();
        using var rawDisk = new LazyRawDisk(diskIndex);

        using var searcher = new ManagementObjectSearcher(
            $"SELECT * FROM Win32_DiskPartition WHERE DiskIndex = {diskIndex}");

        var storage = StoragePartitions(diskIndex);

        foreach (var obj in searcher.Get())
        {
            using var partition = (ManagementObject)obj;
            string partitionId = Text(partition["DeviceID"]) ?? "";
            int index = Convert.ToInt32(partition["Index"] ?? 0);
            ulong offset = Number(partition["StartingOffset"]);
            ulong size = Number(partition["Size"]);

            var volumes = volumesByPartition.GetValueOrDefault(partitionId) ?? [];
            int number = index + 1;

            storage.TryGetValue(offset, out var info);
            if (info is not null)
            {
                number = info.Number;

                // The Storage stack ties the letter to the partition by its offset. Win32_LogicalDiskToPartition goes
                // through Win32_DiskPartition's own numbering, which can point a logical drive of an MBR extended
                // partition at the wrong partition (its usage then showed on another box of the map). Trust the offset.
                if (info.Letter is { } owned && volumesByLetter.TryGetValue($"{owned}:", out var byLetter))
                    volumes = [byLetter];
                else if (info.Letter is null)
                    volumes = volumes.Where(v => v.Letter.Length == 0).ToList();

                // RAW partitions have a letter but no Win32_LogicalDisk, so the volume map misses them.
                if (volumes.Count == 0 && info.Letter is { } letter)
                    volumes = [new LogicalVolumeInfo($"{letter}:", null, null, size, size)];
                // No drive letter: Windows still mounts the volume under \\?\Volume{guid}\ when it knows the
                // file system, and Win32_Volume reports its usage there. Unknown file systems have no such volume.
                else if (volumes.Count == 0 && VolumeGuidPath(info.AccessPaths) is { } path
                         && volumesByGuid.TryGetValue(path, out var unlettered))
                    volumes = [unlettered];
            }

            // Windows reported no file system for it: offline disk, a type it does not mount, or automount off. In that last
            // case the partition often still has a \\?\Volume{guid}\ path, but Win32_Volume shows no file system for it
            // until something mounts it. Either way its file system can still be read straight from the disk.
            string? guidPath = VolumeGuidPath(info?.AccessPaths);
            bool unmounted = volumes.Count == 0 && (diskOffline || info is not null && guidPath is null);
            if (volumes.Count == 0 && rawDisk.ReadUsage(offset, size) is { } usage)
            {
                volumes = [new LogicalVolumeInfo("", usage.Label, usage.FileSystem.ToString(), usage.Size, usage.Free, Unmounted: true)];
                unmounted = true;
            }

            // Like the "Status" column of Disk Management: Boot, Page File, Crash Dump, Active, partition kind.
            char? driveLetter = volumes.Count > 0 && volumes[0].Letter.Length > 0 ? char.ToUpperInvariant(volumes[0].Letter[0]) : null;
            var details = new List<string>();
            if (diskOffline) details.Add("Disk offline");
            else if (unmounted) details.Add("Not mounted");
            if (info?.IsBoot == true) details.Add("Boot");
            if (driveLetter is { } l && files.PageFileDrives.Contains(l)) details.Add("Page File");
            if (driveLetter is { } c && files.CrashDumpDrive == c) details.Add("Crash Dump");
            if (info?.IsActive == true) details.Add("Active");
            if (info?.Kind is { } kind) details.Add(kind);
            if (info?.IsHidden == true) details.Add("Hidden");
            if (info?.IsReadOnly == true) details.Add("Read-only");

            list.Add(new PartitionInfo(
                Index: index,
                Type: Text(partition["Type"]) ?? "Unknown",
                Offset: offset,
                Size: size,
                Boot: partition["BootPartition"] is true,
                Volumes: volumes,
                Number: number,
                Details: details));
        }

        // Windows hides the MSR from Win32_DiskPartition, but the Storage stack lists it with its GPT type.
        var seen = list.Select(p => p.Offset).ToHashSet();
        reserved = storage.Values
            .Where(s => s.Kind == "Reserved Partition" && !seen.Contains(s.Offset))
            .Select(s => new ReservedRange(s.Offset, s.Size))
            .OrderBy(r => r.Offset).ToList();

        return list.OrderBy(p => p.Offset).ToList();
    }

    /// <summary>
    /// Partition number and drive letter as the Storage cmdlets see them, keyed by starting offset.
    /// Best effort: an empty result makes the caller fall back to Index + 1.
    /// </summary>
    private static Dictionary<ulong, StoragePartition> StoragePartitions(int diskIndex)
    {
        var map = new Dictionary<ulong, StoragePartition>();
        try
        {
            var scope = new ManagementScope(@"\\.\root\Microsoft\Windows\Storage");
            using var searcher = new ManagementObjectSearcher(scope, new ObjectQuery(
                "SELECT PartitionNumber, DriveLetter, Offset, Size, IsBoot, IsActive, IsHidden, IsReadOnly, GptType, MbrType, AccessPaths " +
                $"FROM MSFT_Partition WHERE DiskNumber = {diskIndex}"));
            foreach (var obj in searcher.Get())
            {
                using var partition = (ManagementObject)obj;
                char letter = partition["DriveLetter"] is { } raw ? (char)Convert.ToUInt16(raw) : '\0';
                map[Number(partition["Offset"])] = new StoragePartition(
                    Number(partition["Offset"]), Number(partition["Size"]),
                    Convert.ToInt32(partition["PartitionNumber"] ?? 0),
                    char.IsAsciiLetter(letter) ? char.ToUpperInvariant(letter) : null,
                    partition["IsBoot"] is true, partition["IsActive"] is true,
                    partition["IsHidden"] is true, partition["IsReadOnly"] is true,
                    KindOf(Text(partition["GptType"]), partition["MbrType"]),
                    partition["AccessPaths"] as string[]);
            }
        }
        catch (Exception ex) when (ex is ManagementException or UnauthorizedAccessException or InvalidCastException or FormatException)
        {
            map.Clear();
        }
        return map;
    }

    private sealed record StoragePartition(
        ulong Offset, ulong Size,
        int Number, char? Letter, bool IsBoot, bool IsActive, bool IsHidden, bool IsReadOnly, string? Kind,
        string[]? AccessPaths);

    /// <summary>
    /// The volume GUID path ("\\?\Volume{guid}\") among a partition's access paths (MSFT_Partition.AccessPaths also
    /// lists drive letters and folder mount points), or null when Windows mounted no volume on it.
    /// </summary>
    public static string? VolumeGuidPath(IEnumerable<string?>? accessPaths)
    {
        var path = accessPaths?.FirstOrDefault(p => p is not null && p.StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase));
        return path is null ? null : path.EndsWith('\\') ? path : path + '\\';
    }

    private static string? KindOf(string? gptType, object? mbrType)
    {
        if (gptType is not null)
        {
            return gptType.Trim('{', '}').ToLowerInvariant() switch
            {
                "c12a7328-f81f-11d2-ba4b-00a0c93ec93b" => "EFI System Partition",
                "e3c9e316-0b5c-4db8-817d-f92df00215ae" => "Reserved Partition",
                "ebd0a0a2-b9e5-4433-87c0-68b6b72699c7" => "Basic Data Partition",
                "de94bba4-06d1-4d40-a16a-bfd50179d6ac" => "Recovery Partition",
                _ => "Other Partition"
            };
        }
        // MBR type 0x27: the Windows recovery partition (hidden NTFS) on BIOS disks.
        return mbrType is null ? null : IsMbrRecovery(mbrType) ? "Recovery Partition" : "Primary Partition";
    }

    private static bool IsMbrRecovery(object mbrType)
    {
        try { return Convert.ToInt32(mbrType, System.Globalization.CultureInfo.InvariantCulture) == 0x27; }
        catch (Exception ex) when (ex is FormatException or InvalidCastException or OverflowException) { return false; }
    }

    /// <summary>
    /// Partition style per disk number (MSFT_Disk.PartitionStyle: 0 = RAW, 1 = MBR, 2 = GPT) and the disks that are
    /// offline (MSFT_Disk.IsOffline; Windows mounts no volume of theirs). Best effort.
    /// </summary>
    private static Dictionary<int, string> FindPartitionStyles(out HashSet<int> offline)
    {
        var styles = new Dictionary<int, string>();
        offline = [];
        try
        {
            var scope = new ManagementScope(@"\\.\root\Microsoft\Windows\Storage");
            using var searcher = new ManagementObjectSearcher(scope,
                new ObjectQuery("SELECT Number, PartitionStyle, IsOffline FROM MSFT_Disk"));
            foreach (var obj in searcher.Get())
            {
                using var disk = (ManagementObject)obj;
                if (disk["IsOffline"] is true && int.TryParse(Text(disk["Number"]), out int offlineNumber))
                    offline.Add(offlineNumber);
                string? style = Convert.ToInt32(disk["PartitionStyle"] ?? 0) switch
                {
                    0 => "Uninitialized",
                    1 => "MBR",
                    2 => "GPT",
                    _ => null
                };
                if (style is not null && int.TryParse(Text(disk["Number"]), out int number))
                    styles[number] = style;
            }
        }
        catch (Exception ex) when (ex is ManagementException or UnauthorizedAccessException or InvalidCastException or FormatException)
        {
            styles.Clear();
            offline.Clear();
        }
        return styles;
    }

    /// <summary>
    /// Opens the physical disk the first time a partition of it needs to be read directly, and remembers each usage it
    /// read for as long as the partition starts with the same boot sector: an unmounted volume rarely changes, and a
    /// refresh should not count every bitmap again. Any failure (not administrator, a read error) just leaves it unknown.
    /// </summary>
    private sealed class LazyRawDisk(int diskNumber) : IDisposable
    {
        private static readonly Dictionary<(int Disk, ulong Offset, ulong Size), (byte[] Boot, FileSystemUsage Usage)> Cache = [];
        private RawDisk? _disk;
        private bool _failed;

        public FileSystemUsage? ReadUsage(ulong offset, ulong size)
        {
            if (_failed) return null;
            try
            {
                _disk ??= RawDisk.Open(diskNumber);
                var disk = _disk;
                long start = checked((long)offset);
                int Read(long at, Span<byte> destination) =>
                    at < 0 || (ulong)at >= size ? 0 : disk.Read(start + at, destination[..(int)Math.Min((ulong)destination.Length, size - (ulong)at)]);

                var boot = new byte[512];
                if (Read(0, boot) < boot.Length) return null;

                var key = (diskNumber, offset, size);
                lock (Cache)
                {
                    if (Cache.TryGetValue(key, out var cached) && cached.Boot.AsSpan().SequenceEqual(boot))
                        return cached.Usage;
                }

                var usage = FileSystemUsageReader.Read(Read, size);
                lock (Cache)
                {
                    if (usage is null) Cache.Remove(key);
                    else Cache[key] = (boot, usage);
                }
                return usage;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception
                                           or ArgumentException or OverflowException)
            {
                _failed = _disk is null;   // could not open the disk: do not retry for every partition
                return null;
            }
        }

        public void Dispose() => _disk?.Dispose();
    }

    /// <summary>Numbers of the physical disks that are SSDs (MSFT_PhysicalDisk.MediaType 4; best effort).</summary>
    private static HashSet<int> FindSsdDisks()
    {
        var ssds = new HashSet<int>();
        try
        {
            var scope = new ManagementScope(@"\\.\root\Microsoft\Windows\Storage");
            using var searcher = new ManagementObjectSearcher(scope,
                new ObjectQuery("SELECT DeviceId, MediaType FROM MSFT_PhysicalDisk"));
            foreach (var obj in searcher.Get())
            {
                using var disk = (ManagementObject)obj;
                if (Convert.ToInt32(disk["MediaType"] ?? 0) == 4 && int.TryParse(Text(disk["DeviceId"]), out int number))
                    ssds.Add(number);
            }
        }
        catch (Exception ex) when (ex is ManagementException or UnauthorizedAccessException or InvalidCastException or FormatException)
        {
            ssds.Clear();
        }
        return ssds;
    }

    private sealed record SystemFiles(HashSet<char> PageFileDrives, char? CrashDumpDrive);

    /// <summary>Drives that hold a page file and the crash dump (read-only; best effort).</summary>
    private static SystemFiles FindSystemFiles()
    {
        var pageFiles = new HashSet<char>();
        try
        {
            using var searcher = new ManagementObjectSearcher("SELECT Name FROM Win32_PageFileUsage");
            foreach (var obj in searcher.Get())
            {
                using var usage = (ManagementObject)obj;
                if (Text(usage["Name"]) is { Length: > 1 } name && char.IsAsciiLetter(name[0]))
                    pageFiles.Add(char.ToUpperInvariant(name[0]));
            }
        }
        catch (ManagementException) { }

        // The dump file (%SystemRoot%\MEMORY.DMP by default) lives on the Windows drive when dumps are enabled.
        char? crashDump = null;
        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\CrashControl");
            string? dumpFile = Environment.ExpandEnvironmentVariables(key?.GetValue("DumpFile") as string ?? "");
            if (key?.GetValue("CrashDumpEnabled") is int enabled && enabled != 0 && dumpFile.Length > 1 && char.IsAsciiLetter(dumpFile[0]))
                crashDump = char.ToUpperInvariant(dumpFile[0]);
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException) { }

        return new SystemFiles(pageFiles, crashDump);
    }

    /// <summary>Partition DeviceID (e.g. "Disk #0, Partition #1") → logical volumes on it.</summary>
    private static Dictionary<string, List<LogicalVolumeInfo>> MapVolumes(out Dictionary<string, LogicalVolumeInfo> byLetter)
    {
        var logicalDisks = new Dictionary<string, LogicalVolumeInfo>(StringComparer.OrdinalIgnoreCase);
        using (var logicalSearcher = new ManagementObjectSearcher("SELECT * FROM Win32_LogicalDisk"))
        {
            foreach (var obj in logicalSearcher.Get())
            {
                using var volume = (ManagementObject)obj;
                string letter = Text(volume["DeviceID"]) ?? "?";
                logicalDisks[letter] = new LogicalVolumeInfo(
                    Letter: letter,
                    Label: Text(volume["VolumeName"]),
                    FileSystem: Text(volume["FileSystem"]),
                    Size: Number(volume["Size"]),
                    Free: Number(volume["FreeSpace"]));
            }
        }

        var map = new Dictionary<string, List<LogicalVolumeInfo>>(StringComparer.OrdinalIgnoreCase);
        byLetter = logicalDisks;
        using var searcher = new ManagementObjectSearcher("SELECT * FROM Win32_LogicalDiskToPartition");
        foreach (var obj in searcher.Get())
        {
            using var link = (ManagementObject)obj;
            string? partitionId = ExtractDeviceId(Text(link["Antecedent"]));
            string? letter = ExtractDeviceId(Text(link["Dependent"]));
            if (partitionId is null || letter is null || !logicalDisks.TryGetValue(letter, out var info))
                continue;

            if (!map.TryGetValue(partitionId, out var list))
                map[partitionId] = list = [];
            list.Add(info);
        }

        return map;
    }

    /// <summary>
    /// Volumes with a recognized file system, keyed by volume GUID path, including the ones without a drive letter
    /// (Win32_LogicalDisk only lists lettered volumes). Best effort: an empty result keeps those partitions unknown.
    /// </summary>
    private static Dictionary<string, LogicalVolumeInfo> MapVolumesByGuid()
    {
        var map = new Dictionary<string, LogicalVolumeInfo>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var searcher = new ManagementObjectSearcher(
                "SELECT DeviceID, Label, FileSystem, Capacity, FreeSpace FROM Win32_Volume");
            foreach (var obj in searcher.Get())
            {
                using var volume = (ManagementObject)obj;
                // No file system (RAW, ext4, a locked BitLocker volume...): Windows cannot report its usage.
                if (VolumeGuidPath([Text(volume["DeviceID"])]) is not { } path || Text(volume["FileSystem"]) is not { } fileSystem)
                    continue;
                map[path] = new LogicalVolumeInfo(
                    Letter: "",
                    Label: Text(volume["Label"]),
                    FileSystem: fileSystem,
                    Size: Number(volume["Capacity"]),
                    Free: Number(volume["FreeSpace"]),
                    VolumePath: path);
            }
        }
        catch (Exception ex) when (ex is ManagementException or UnauthorizedAccessException or InvalidCastException or FormatException)
        {
            map.Clear();
        }
        return map;
    }

    /// <summary>Extracts the DeviceID value from a WMI object path (…DeviceID="value").</summary>
    private static string? ExtractDeviceId(string? path)
    {
        if (path is null) return null;
        int start = path.IndexOf('"');
        int end = path.LastIndexOf('"');
        return start >= 0 && end > start ? path[(start + 1)..end] : null;
    }

    private static string? Text(object? value)
    {
        var s = value?.ToString();
        return string.IsNullOrWhiteSpace(s) ? null : s;
    }

    private static ulong Number(object? value) =>
        value is null ? 0UL : Convert.ToUInt64(value);
}
