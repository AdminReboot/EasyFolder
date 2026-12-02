using System.Runtime.InteropServices;
using ComTypes = System.Runtime.InteropServices.ComTypes;

namespace EasyFolder;

/// <summary>
/// Sao chép / cắt / dán file qua clipboard của Windows, theo đúng cách File Explorer làm, nhưng
/// không dựng menu chuột phải. Dựng menu bắt mọi phần mở rộng của shell (Google Drive, WinRAR,
/// antivirus...) nạp vào, mất vài trăm ms tới vài giây, trong khi chỉ cần dữ liệu của các file.
/// </summary>
internal static class FileClipboard
{
    private const int DROPEFFECT_COPY = 1;
    private const int DROPEFFECT_MOVE = 2;
    private const uint SFVM_SETCLIPBOARD = 0x10;
    private const uint GMEM_MOVEABLE_ZEROINIT = 0x0042;

    // Định dạng Explorer dùng để đánh dấu dữ liệu trên clipboard là "cắt" (move) hay "chép" (copy).
    private static readonly short CfPreferredDropEffect = (short)Native.RegisterClipboardFormat("Preferred DropEffect");
    private static readonly Guid BHID_SFUIObject = new("3981e225-f559-11d3-8e3a-00c04f6837d5");
    private static readonly Guid IID_IShellItem = new("43826d1e-e718-42ee-bc55-a1e261c37bfe");
    private static readonly Guid IID_IDropTarget = new("00000122-0000-0000-c000-000000000046");

    private static ComTypes.IDataObject? owned;

    /// <summary>Đưa các file (dữ liệu lấy từ danh sách file) lên clipboard; <paramref name="viewHwnd"/> để làm mờ file khi cắt.</summary>
    public static bool Put(object selection, bool cut, IntPtr viewHwnd)
    {
        if (selection is not ComTypes.IDataObject data) return false;
        SetDropEffect(data, cut ? DROPEFFECT_MOVE : DROPEFFECT_COPY);
        if (Native.OleSetClipboard(data) != 0) return false;
        owned = data;
        // Làm mờ file vừa cắt (hoặc bỏ làm mờ khi chép), như Explorer.
        if (viewHwnd != IntPtr.Zero) Native.SHShellFolderView_Message(viewHwnd, SFVM_SETCLIPBOARD, (IntPtr)(cut ? DROPEFFECT_MOVE : DROPEFFECT_COPY));
        return true;
    }

    /// <summary>
    /// Dán nội dung clipboard vào <paramref name="folder"/>: thả dữ liệu lên thư mục như kéo thả.
    /// (SHSimulateDrop làm đúng việc này nhưng shell32 không xuất nó theo tên.)
    /// </summary>
    public static bool Paste(string folder)
    {
        if (Native.OleGetClipboard(out ComTypes.IDataObject? data) != 0 || data == null) return false;

        Guid iidItem = IID_IShellItem;
        if (Native.SHCreateItemFromParsingName(folder, IntPtr.Zero, ref iidItem, out IntPtr pItem) != 0) return false;
        IntPtr dropTarget = IntPtr.Zero;
        try
        {
            var item = (IShellItemBind)Marshal.GetObjectForIUnknown(pItem);
            Guid bhid = BHID_SFUIObject, iidDrop = IID_IDropTarget;
            if (item.BindToHandler(IntPtr.Zero, ref bhid, ref iidDrop, out dropTarget) != 0) return false;

            // Giống thả file bằng chuột, chỉ cho phép đúng hiệu ứng đã chọn khi chép/cắt.
            int effect = ReadDropEffect(data);
            var target = (IDropTarget)Marshal.GetObjectForIUnknown(dropTarget);
            var point = new POINTL();
            uint allowed = (uint)effect;
            if (target.DragEnter(data, 0, point, ref allowed) != 0 || allowed == 0)
            {
                target.DragLeave();
                return false;
            }
            if (target.Drop(data, 0, point, ref allowed) != 0) return false;

            // Dán xong file đã cắt thì nó không còn ở chỗ cũ: xoá clipboard như Explorer.
            if (effect == DROPEFFECT_MOVE) Native.OleSetClipboard(null);
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (dropTarget != IntPtr.Zero) Marshal.Release(dropTarget);
            Marshal.Release(pItem);
        }
    }

    /// <summary>
    /// Clipboard chỉ giữ tham chiếu tới dữ liệu trong tiến trình này; trước khi thoát phải ghi hẳn
    /// dữ liệu ra clipboard để vẫn dán được ở chương trình khác.
    /// </summary>
    public static void FlushIfOwned()
    {
        try
        {
            if (owned != null && Native.OleIsCurrentClipboard(owned) == 0) Native.OleFlushClipboard();
        }
        catch { /* đang thoát, bỏ qua */ }
        owned = null;
    }

    private static ComTypes.FORMATETC DropEffectFormat() => new()
    {
        cfFormat = CfPreferredDropEffect,
        dwAspect = ComTypes.DVASPECT.DVASPECT_CONTENT,
        lindex = -1,
        tymed = ComTypes.TYMED.TYMED_HGLOBAL,
    };

    private static void SetDropEffect(ComTypes.IDataObject data, int effect)
    {
        IntPtr h = Native.GlobalAlloc(GMEM_MOVEABLE_ZEROINIT, (UIntPtr)4);
        if (h == IntPtr.Zero) return;
        Marshal.WriteInt32(Native.GlobalLock(h), effect);
        Native.GlobalUnlock(h);

        var format = DropEffectFormat();
        var medium = new ComTypes.STGMEDIUM { tymed = ComTypes.TYMED.TYMED_HGLOBAL, unionmember = h };
        try { data.SetData(ref format, ref medium, true); }
        catch { Native.GlobalFree(h); }
    }

    private static int ReadDropEffect(ComTypes.IDataObject data)
    {
        try
        {
            var format = DropEffectFormat();
            data.GetData(ref format, out ComTypes.STGMEDIUM medium);
            try
            {
                int value = Marshal.ReadInt32(Native.GlobalLock(medium.unionmember));
                Native.GlobalUnlock(medium.unionmember);
                return (value & DROPEFFECT_MOVE) != 0 ? DROPEFFECT_MOVE : DROPEFFECT_COPY;
            }
            finally
            {
                Native.ReleaseStgMedium(ref medium);
            }
        }
        catch
        {
            return DROPEFFECT_COPY;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINTL
    {
        public int X, Y;
    }

    [ComImport, Guid("00000122-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDropTarget
    {
        [PreserveSig] int DragEnter([MarshalAs(UnmanagedType.Interface)] ComTypes.IDataObject pDataObj, uint grfKeyState, POINTL pt, ref uint pdwEffect);
        [PreserveSig] int DragOver(uint grfKeyState, POINTL pt, ref uint pdwEffect);
        [PreserveSig] int DragLeave();
        [PreserveSig] int Drop([MarshalAs(UnmanagedType.Interface)] ComTypes.IDataObject pDataObj, uint grfKeyState, POINTL pt, ref uint pdwEffect);
    }

    [ComImport, Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItemBind
    {
        [PreserveSig] int BindToHandler(IntPtr pbc, ref Guid bhid, ref Guid riid, out IntPtr ppv);
    }
}
