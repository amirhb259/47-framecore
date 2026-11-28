// =====================================================================================
//  Storage medium of the volume that holds a path: path → volume (GetVolumePathName +
//  GetVolumeNameForVolumeMountPoint) → disk (IOCTL_VOLUME_GET_VOLUME_DISK_EXTENTS) → IOCTL_STORAGE_QUERY_PROPERTY
//  (StorageDeviceSeekPenaltyProperty, StorageAdapterProperty, StorageDeviceProperty). Every handle is opened with access
//  0 (query only), which needs no administrator rights. Falls back to querying the volume itself when the disk cannot be
//  resolved (spanned volumes, Storage Spaces). Never throws.
// =====================================================================================
using System.Buffers.Binary;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using ZenkaiBooster.Core;
using static ZenkaiBooster.Hardware.HardwareNative;

namespace ZenkaiBooster.Hardware;

internal static class StorageProbe
{
    private const string Src = "Hardware";

    public static StorageInfo Probe(string? path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path)) return StorageInfo.Unknown(path);
            string full = Path.GetFullPath(path);
            if (full.StartsWith(@"\\", StringComparison.Ordinal) && !full.StartsWith(@"\\?\", StringComparison.Ordinal))
                return new StorageInfo(path, StorageKind.Unknown, null, null, null, IsNetwork: true);

            var volPath = new char[1024];
            if (!GetVolumePathNameW(full, volPath, volPath.Length))
            {
                Log.Debug(Src, $"Laufwerk für „{path}“ nicht ermittelbar (Fehler {Marshal.GetLastWin32Error()}).");
                return StorageInfo.Unknown(path);
            }
            string mountPoint = Terminated(volPath);
            if (GetDriveTypeW(mountPoint) == DRIVE_REMOTE)
                return new StorageInfo(path, StorageKind.Unknown, null, null, null, IsNetwork: true);

            var volName = new char[260];
            string volumeDevice;
            if (GetVolumeNameForVolumeMountPointW(mountPoint, volName, volName.Length))
                volumeDevice = Terminated(volName).TrimEnd('\\');              // \\?\Volume{GUID}
            else if (mountPoint.Length >= 2 && mountPoint[1] == ':')
                volumeDevice = @"\\.\" + mountPoint[..2];                        // \\.\C:
            else
                return StorageInfo.Unknown(path);

            using SafeFileHandle volume = Open(volumeDevice);
            if (volume.IsInvalid)
            {
                Log.Debug(Src, $"Volume {volumeDevice} nicht abfragbar (Fehler {Marshal.GetLastWin32Error()}).");
                return StorageInfo.Unknown(path);
            }

            int? disk = SingleDiskNumber(volume);
            if (disk is not null)
            {
                using SafeFileHandle drive = Open($@"\\.\PhysicalDrive{disk.Value}");
                if (!drive.IsInvalid)
                {
                    var r = Query(drive, path);
                    if (r.Kind != StorageKind.Unknown || r.BusType != null) return r;
                }
            }
            return Query(volume, path);
        }
        catch (Exception ex)
        {
            Log.Debug(Src, $"Speichermedium für „{path}“ nicht ermittelbar: {ex.Message}");
            return StorageInfo.Unknown(path);
        }
    }

    private static SafeFileHandle Open(string device) =>
        CreateFileW(device, 0, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);

    private static string Terminated(char[] buf)
    {
        int n = Array.IndexOf(buf, '\0');
        return new string(buf, 0, n < 0 ? buf.Length : n);
    }

    /// <summary>Disk number when the volume lives on exactly one disk, else null.</summary>
    private static int? SingleDiskNumber(SafeFileHandle volume)
    {
        var buf = new byte[8 + 24 * 4];
        if (!DeviceIoControl(volume, IOCTL_VOLUME_GET_VOLUME_DISK_EXTENTS, IntPtr.Zero, 0, buf, buf.Length, out int got, IntPtr.Zero))
            return null;
        if (got < 8 + 24) return null;
        uint count = BinaryPrimitives.ReadUInt32LittleEndian(buf);
        if (count == 0) return null;
        int first = (int)BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(8));
        for (int i = 1; i < count && 8 + 24 * (i + 1) <= got; i++)
            if ((int)BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(8 + 24 * i)) != first) return null;
        return count * 24 + 8 <= got ? first : null;
    }

    private static StorageInfo Query(SafeFileHandle h, string? path)
    {
        bool? seekPenalty = null;
        byte[]? sp = QueryProperty(h, StorageDeviceSeekPenaltyProperty, 64);
        if (sp is { Length: >= 9 } && BinaryPrimitives.ReadUInt32LittleEndian(sp.AsSpan(4)) >= 9) seekPenalty = sp[8] != 0;

        int? bus = null;
        string? model = null;
        byte[]? dev = QueryProperty(h, StorageDeviceProperty, 1024);
        if (dev is { Length: >= 32 })
        {
            uint busType = BinaryPrimitives.ReadUInt32LittleEndian(dev.AsSpan(28));
            if (busType is > 0 and < 0x7F) bus = (int)busType;
            int vendorOff = (int)BinaryPrimitives.ReadUInt32LittleEndian(dev.AsSpan(12));
            int productOff = (int)BinaryPrimitives.ReadUInt32LittleEndian(dev.AsSpan(16));
            string? vendor = AnsiAt(dev, vendorOff), product = AnsiAt(dev, productOff);
            model = product is null ? null
                : vendor is null || product.StartsWith(vendor, StringComparison.OrdinalIgnoreCase) ? product
                : vendor + " " + product;
        }
        if (bus is null)
        {
            byte[]? ad = QueryProperty(h, StorageAdapterProperty, 64);
            if (ad is { Length: >= 25 } && ad[24] is > 0 and < 0x7F) bus = ad[24];
        }
        return new StorageInfo(path, Classify(bus, seekPenalty), BusName(bus), seekPenalty, model, false);
    }

    private static byte[]? QueryProperty(SafeFileHandle h, int propertyId, int size)
    {
        var q = new STORAGE_PROPERTY_QUERY { PropertyId = propertyId, QueryType = PropertyStandardQuery };
        var buf = new byte[size];
        if (!DeviceIoControl(h, IOCTL_STORAGE_QUERY_PROPERTY, ref q, Marshal.SizeOf<STORAGE_PROPERTY_QUERY>(), buf, buf.Length,
                out int got, IntPtr.Zero) || got < 8)
            return null;
        return got < buf.Length ? buf.AsSpan(0, got).ToArray() : buf;
    }

    private static string? AnsiAt(byte[] buf, int offset)
    {
        if (offset <= 0 || offset >= buf.Length) return null;
        int end = Array.IndexOf(buf, (byte)0, offset);
        if (end < 0) end = buf.Length;
        string s = Encoding.ASCII.GetString(buf, offset, end - offset).Trim();
        return s.Length == 0 ? null : s;
    }

    // STORAGE_BUS_TYPE (winioctl.h)
    private const int BusAtapi = 2, BusAta = 3, BusUsb = 7, BusRaid = 8, BusSas = 10, BusSata = 11, BusSd = 12, BusMmc = 13,
        BusVirtual = 14, BusFileBackedVirtual = 15, BusSpaces = 16, BusNvme = 17, BusScm = 18, BusUfs = 19;

    /// <summary>Medium from bus type and seek penalty. A rotating disk is HDD on any bus; NVMe is never rotating.</summary>
    internal static StorageKind Classify(int? bus, bool? seekPenalty)
    {
        if (bus == BusNvme) return StorageKind.Nvme;
        if (seekPenalty == true) return StorageKind.Hdd;
        if (seekPenalty == false)
            return bus is BusSata or BusAta ? StorageKind.SataSsd : StorageKind.Ssd;
        return StorageKind.Unknown;
    }

    internal static string? BusName(int? bus) => bus switch
    {
        null => null,
        1 => "SCSI",
        BusAtapi => "ATAPI",
        BusAta => "ATA",
        4 => "IEEE 1394",
        5 => "SSA",
        6 => "Fibre Channel",
        BusUsb => "USB",
        BusRaid => "RAID",
        9 => "iSCSI",
        BusSas => "SAS",
        BusSata => "SATA",
        BusSd => "SD",
        BusMmc => "MMC",
        BusVirtual => "Virtuell",
        BusFileBackedVirtual => "Virtuell (Datei)",
        BusSpaces => "Speicherplätze",
        BusNvme => "NVMe",
        BusScm => "SCM",
        BusUfs => "UFS",
        _ => $"Bus {bus}"
    };
}
