// 分层围栏的 OLE 拖放接收：标准 IDropTarget，CF_HDROP 取真实文件路径；
// 只接受 Copy 效果（拖入只加引用，绝不移动桌面源文件）。
using System;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;

namespace Fangcun
{
    [ComImport, Guid("00000122-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IDropTarget
    {
        [PreserveSig] int DragEnter(IntPtr dataObj, uint keyState, LayeredNative.POINT pt, ref uint effect);
        [PreserveSig] int DragOver(uint keyState, LayeredNative.POINT pt, ref uint effect);
        [PreserveSig] int DragLeave();
        [PreserveSig] int Drop(IntPtr dataObj, uint keyState, LayeredNative.POINT pt, ref uint effect);
    }

    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    internal sealed class LayeredDropTarget : IDropTarget
    {
        const uint EFFECT_NONE = 0, EFFECT_COPY = 1;
        static readonly FORMATETC Hdrop = new()
        {
            cfFormat = 15, dwAspect = DVASPECT.DVASPECT_CONTENT, lindex = -1, tymed = TYMED.TYMED_HGLOBAL
        };

        readonly Action<string[]> _onDrop;
        readonly Action<bool>? _onHover;   // true=拖入(高亮) false=离开
        public LayeredDropTarget(Action<string[]> onDrop, Action<bool>? onHover = null)
        {
            _onDrop = onDrop; _onHover = onHover;
        }

        public int DragEnter(IntPtr dataObj, uint keyState, LayeredNative.POINT pt, ref uint effect)
        {
            bool files = HasFiles(dataObj);
            effect = files ? EFFECT_COPY : EFFECT_NONE;
            if (files) _onHover?.Invoke(true);
            return 0;
        }
        public int DragOver(uint keyState, LayeredNative.POINT pt, ref uint effect) { effect = EFFECT_COPY; _onHover?.Invoke(true); return 0; }
        public int DragLeave() { _onHover?.Invoke(false); return 0; }
        public int Drop(IntPtr dataObj, uint keyState, LayeredNative.POINT pt, ref uint effect)
        {
            _onHover?.Invoke(false);
            var paths = ReadPaths(dataObj);
            if (paths.Length > 0) _onDrop(paths);
            effect = paths.Length > 0 ? EFFECT_COPY : EFFECT_NONE;
            return 0;
        }

        static bool HasFiles(IntPtr p)
        {
            if (p == IntPtr.Zero) return false;
            object? o = null;
            try
            {
                o = Marshal.GetObjectForIUnknown(p);
                if (o is not System.Runtime.InteropServices.ComTypes.IDataObject d) return false;
                var f = Hdrop;
                return d.QueryGetData(ref f) == 0;
            }
            catch { return false; }
            finally { if (o != null) Marshal.ReleaseComObject(o); }
        }

        static string[] ReadPaths(IntPtr p)
        {
            if (p == IntPtr.Zero) return Array.Empty<string>();
            object? o = null;
            try
            {
                o = Marshal.GetObjectForIUnknown(p);
                if (o is not System.Runtime.InteropServices.ComTypes.IDataObject d) return Array.Empty<string>();
                var f = Hdrop;
                d.GetData(ref f, out STGMEDIUM medium);
                try
                {
                    if (medium.tymed != TYMED.TYMED_HGLOBAL || medium.unionmember == IntPtr.Zero)
                        return Array.Empty<string>();
                    uint n = LayeredNative.DragQueryFile(medium.unionmember, uint.MaxValue, null, 0);
                    var list = new System.Collections.Generic.List<string>();
                    for (uint i = 0; i < n; i++)
                    {
                        var sb = new StringBuilder(2048);
                        if (LayeredNative.DragQueryFile(medium.unionmember, i, sb, (uint)sb.Capacity) > 0)
                            list.Add(sb.ToString());
                    }
                    return list.ToArray();
                }
                finally { LayeredNative.ReleaseStgMedium(ref medium); }
            }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"[LayeredDrop] 读取失败: {ex.Message}"); return Array.Empty<string>(); }
            finally { if (o != null) Marshal.ReleaseComObject(o); }
        }
    }
}
