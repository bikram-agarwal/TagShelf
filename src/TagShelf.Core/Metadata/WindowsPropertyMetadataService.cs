using System.Runtime.InteropServices;

namespace TagShelf.Core.Metadata;

/// <summary>
/// Reads and writes Windows Explorer-compatible tags (System.Keywords) and core media properties
/// directly via the native Windows Property System (IPropertyStore).
/// </summary>
public sealed class WindowsPropertyMetadataService : IMetadataService
{
    private static readonly PropertyKey PkeyTitle = new(new Guid("F29F85E0-4FF9-1068-AB91-08002B27B3D9"), 2);
    private static readonly PropertyKey PkeySubject = new(new Guid("F29F85E0-4FF9-1068-AB91-08002B27B3D9"), 3);
    private static readonly PropertyKey PkeyKeywords = new(new Guid("F29F85E0-4FF9-1068-AB91-08002B27B3D9"), 5);
    private static readonly PropertyKey PkeyComment = new(new Guid("F29F85E0-4FF9-1068-AB91-08002B27B3D9"), 6);
    private static readonly PropertyKey PkeyRating = new(new Guid("64440492-4C8B-11D1-8B70-080036B11A03"), 9);
    private static readonly PropertyKey PkeyPhotoDateTaken = new(new Guid("14B81DA1-0135-4D31-96D9-6CBFC9671A99"), 36867);
    private static readonly PropertyKey PkeyMediaDateEncoded = new(new Guid("2E4B640D-5019-46D8-8881-55414CC5CAA0"), 100);
    private static readonly PropertyKey PkeyImageHorizontalSize = new(new Guid("6444048F-4C8B-11D1-8B70-080036B11A03"), 3);
    private static readonly PropertyKey PkeyImageVerticalSize = new(new Guid("6444048F-4C8B-11D1-8B70-080036B11A03"), 4);
    private static readonly PropertyKey PkeyVideoFrameWidth = new(new Guid("64440491-4C8B-11D1-8B70-080036B11A03"), 3);
    private static readonly PropertyKey PkeyVideoFrameHeight = new(new Guid("64440491-4C8B-11D1-8B70-080036B11A03"), 4);
    private static readonly PropertyKey PkeyMediaDuration = new(new Guid("64440490-4C8B-11D1-8B70-080036B11A03"), 3);

    private static readonly Guid IidPropertyStore = new("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99");

    private const uint GpsDefault = 0x0;
    private const uint GpsReadWrite = 0x2;
    private const uint GpsFastPropertiesOnly = 0x8;
    private const uint GpsBestEffort = 0x40;

    private const int HResultSharingViolation = unchecked((int)0x80070020); // HRESULT_FROM_WIN32(ERROR_SHARING_VIOLATION)
    private const int HResultLockViolation = unchecked((int)0x80070021);    // HRESULT_FROM_WIN32(ERROR_LOCK_VIOLATION)

    private const uint ShcneUpdateItem = 0x00002000;
    private const uint ShcnfPathW = 0x0005;

    public MediaMetadata ReadMetadata(string filePath, bool isCloudOnly)
    {
        uint flags = isCloudOnly
            ? (GpsFastPropertiesOnly | GpsBestEffort)
            : (GpsDefault | GpsBestEffort);

        int hresult = SHGetPropertyStoreFromParsingName(filePath, IntPtr.Zero, flags, IidPropertyStore, out var store);
        if (hresult < 0 || store is null)
        {
            // A locked file is a temporary condition; don't let it be recorded as "no tags, 0x0" (see FileInUseException).
            if (hresult is HResultSharingViolation or HResultLockViolation)
            {
                throw new FileInUseException(filePath, hresult);
            }

            return new MediaMetadata([], null, 0, 0, 0) { IsReadable = false };
        }

        try
        {
            var tags = ReadStringVector(store, PkeyKeywords);
            var dateTaken = ReadFileTime(store, PkeyPhotoDateTaken) ?? ReadFileTime(store, PkeyMediaDateEncoded);
            int width = (int)(ReadUInt32(store, PkeyImageHorizontalSize) ?? ReadUInt32(store, PkeyVideoFrameWidth) ?? 0);
            int height = (int)(ReadUInt32(store, PkeyImageVerticalSize) ?? ReadUInt32(store, PkeyVideoFrameHeight) ?? 0);
            ulong duration100Ns = ReadUInt64(store, PkeyMediaDuration) ?? 0;
            double durationSeconds = duration100Ns > 0 ? duration100Ns / 10_000_000.0 : 0;
            int rating = MapWindowsRatingToStars(ReadUInt32(store, PkeyRating) ?? 0);
            string? title = ReadString(store, PkeyTitle);
            string? subject = ReadString(store, PkeySubject);
            string? comments = ReadString(store, PkeyComment);

            return new MediaMetadata(tags, dateTaken, width, height, durationSeconds, rating, title, subject, comments);
        }
        finally
        {
            Marshal.ReleaseComObject(store);
        }
    }

    public void WriteTags(string filePath, IReadOnlyList<string> tags, bool preserveDateModified)
    {
        var normalizedTags = NormalizeTags(tags);
        var originalWriteTime = File.GetLastWriteTimeUtc(filePath);

        int hresult = SHGetPropertyStoreFromParsingName(filePath, IntPtr.Zero, GpsReadWrite, IidPropertyStore, out var store);
        if (hresult < 0 || store is null)
        {
            Marshal.ThrowExceptionForHR(hresult);
            return;
        }

        try
        {
            var key = PkeyKeywords;
            PropVariant propVariant = default;
            if (normalizedTags.Length > 0)
            {
                hresult = InitPropVariantFromStringVector(normalizedTags, (uint)normalizedTags.Length, out propVariant);
                if (hresult < 0) Marshal.ThrowExceptionForHR(hresult);
            }

            try
            {
                hresult = store.SetValue(ref key, ref propVariant);
                if (hresult < 0) Marshal.ThrowExceptionForHR(hresult);

                hresult = store.Commit();
                if (hresult < 0) Marshal.ThrowExceptionForHR(hresult);
            }
            finally
            {
                PropVariantClear(ref propVariant);
            }
        }
        finally
        {
            Marshal.ReleaseComObject(store);
        }

        if (preserveDateModified)
        {
            File.SetLastWriteTimeUtc(filePath, originalWriteTime);
        }

        SHChangeNotify(ShcneUpdateItem, ShcnfPathW, filePath, IntPtr.Zero);
    }

    public void WriteRating(string filePath, int stars, bool preserveDateModified)
    {
        int clamped = Math.Clamp(stars, 0, 5);
        uint windowsRating = MapStarsToWindowsRating(clamped);
        var originalWriteTime = File.GetLastWriteTimeUtc(filePath);

        int hresult = SHGetPropertyStoreFromParsingName(filePath, IntPtr.Zero, GpsReadWrite, IidPropertyStore, out var store);
        if (hresult < 0 || store is null)
        {
            Marshal.ThrowExceptionForHR(hresult);
            return;
        }

        try
        {
            var key = PkeyRating;
            PropVariant propVariant = default;
            if (windowsRating > 0)
            {
                const ushort vtUi4 = 19;
                propVariant.vt = vtUi4;
                propVariant.ptr1 = new IntPtr(unchecked((int)windowsRating));
            }

            hresult = store.SetValue(ref key, ref propVariant);
            if (hresult < 0) Marshal.ThrowExceptionForHR(hresult);

            hresult = store.Commit();
            if (hresult < 0) Marshal.ThrowExceptionForHR(hresult);
        }
        finally
        {
            Marshal.ReleaseComObject(store);
        }

        if (preserveDateModified)
        {
            File.SetLastWriteTimeUtc(filePath, originalWriteTime);
        }

        SHChangeNotify(ShcneUpdateItem, ShcnfPathW, filePath, IntPtr.Zero);
    }

    public static int MapWindowsRatingToStars(uint windowsRating) => windowsRating switch
    {
        0 => 0,
        <= 12 => 1,
        <= 37 => 2,
        <= 62 => 3,
        <= 87 => 4,
        _ => 5
    };

    public static uint MapStarsToWindowsRating(int stars) => stars switch
    {
        1 => 1,
        2 => 25,
        3 => 50,
        4 => 75,
        5 => 99,
        _ => 0
    };

    public static string[] NormalizeTags(IReadOnlyList<string> tags)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<string>(tags.Count);
        foreach (var rawTag in tags)
        {
            var trimmed = rawTag.Trim();
            if (trimmed.Length > 0 && seen.Add(trimmed))
            {
                result.Add(trimmed);
            }
        }
        return result.ToArray();
    }

    private static string? ReadString(IPropertyStore store, PropertyKey key)
    {
        int hresult = store.GetValue(ref key, out var propVariant);
        if (hresult < 0) return null;

        try
        {
            const ushort vtLpWstr = 31;
            if (propVariant.vt == vtLpWstr && propVariant.ptr1 != IntPtr.Zero)
            {
                var value = Marshal.PtrToStringUni(propVariant.ptr1)?.Trim();
                return string.IsNullOrEmpty(value) ? null : value;
            }
            return null;
        }
        finally
        {
            PropVariantClear(ref propVariant);
        }
    }

    private static unsafe string[] ReadStringVector(IPropertyStore store, PropertyKey key)
    {
        int hresult = store.GetValue(ref key, out var propVariant);
        if (hresult < 0) return [];

        try
        {
            const ushort vtLpWstr = 31;
            const ushort vtVector = 0x1000;

            if (propVariant.vt == vtLpWstr && propVariant.ptr1 != IntPtr.Zero)
            {
                var single = Marshal.PtrToStringUni(propVariant.ptr1);
                return string.IsNullOrWhiteSpace(single) ? [] : NormalizeTags([single]);
            }

            if (propVariant.vt == (vtVector | vtLpWstr))
            {
                uint count = (uint)propVariant.ptr1.ToInt64();
                if (count == 0 || propVariant.ptr2 == IntPtr.Zero) return [];
                var values = new List<string>((int)count);
                var pointerArray = (IntPtr*)propVariant.ptr2;
                for (int index = 0; index < count; index++)
                {
                    var text = Marshal.PtrToStringUni(pointerArray[index]);
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        values.Add(text);
                    }
                }
                return NormalizeTags(values);
            }

            return [];
        }
        finally
        {
            PropVariantClear(ref propVariant);
        }
    }

    private static DateTime? ReadFileTime(IPropertyStore store, PropertyKey key)
    {
        int hresult = store.GetValue(ref key, out var propVariant);
        if (hresult < 0) return null;

        try
        {
            const ushort vtFileTime = 64;
            if (propVariant.vt == vtFileTime)
            {
                long fileTime = propVariant.ptr1.ToInt64();
                if (fileTime > 0)
                {
                    return DateTime.FromFileTimeUtc(fileTime);
                }
            }
            return null;
        }
        finally
        {
            PropVariantClear(ref propVariant);
        }
    }

    private static uint? ReadUInt32(IPropertyStore store, PropertyKey key)
    {
        int hresult = store.GetValue(ref key, out var propVariant);
        if (hresult < 0) return null;

        try
        {
            const ushort vtUi4 = 19;
            const ushort vtI4 = 3;
            if (propVariant.vt == vtUi4 || propVariant.vt == vtI4)
            {
                return (uint)(propVariant.ptr1.ToInt64() & 0xFFFFFFFF);
            }
            return null;
        }
        finally
        {
            PropVariantClear(ref propVariant);
        }
    }

    private static ulong? ReadUInt64(IPropertyStore store, PropertyKey key)
    {
        int hresult = store.GetValue(ref key, out var propVariant);
        if (hresult < 0) return null;

        try
        {
            const ushort vtUi8 = 21;
            const ushort vtI8 = 20;
            if (propVariant.vt == vtUi8 || propVariant.vt == vtI8)
            {
                return unchecked((ulong)propVariant.ptr1.ToInt64());
            }
            return null;
        }
        finally
        {
            PropVariantClear(ref propVariant);
        }
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct PropertyKey(Guid fmtid, uint pid)
    {
        public Guid fmtid = fmtid;
        public uint pid = pid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropVariant
    {
        public ushort vt;
        public ushort wReserved1;
        public ushort wReserved2;
        public ushort wReserved3;
        public IntPtr ptr1;
        public IntPtr ptr2;
    }

    [ComImport]
    [Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int GetAt(uint index, out PropertyKey propertyKey);
        [PreserveSig] int GetValue(ref PropertyKey key, out PropVariant propVariant);
        [PreserveSig] int SetValue(ref PropertyKey key, ref PropVariant propVariant);
        [PreserveSig] int Commit();
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHGetPropertyStoreFromParsingName(
        string pszPath,
        IntPtr pbc,
        uint flags,
        in Guid riid,
        out IPropertyStore? ppv);

    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(ref PropVariant propVariant);

    [DllImport("propsys.dll", CharSet = CharSet.Unicode)]
    private static extern int InitPropVariantFromStringVector(
        [MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.LPWStr)] string[] values,
        uint count,
        out PropVariant propVariant);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern void SHChangeNotify(uint eventId, uint flags, string item1, IntPtr item2);
}
