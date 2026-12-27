using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;

namespace WindowsCalendar.Desktop;

// System.AppUserModel properties are shared by HWNDs and Windows shell links.
internal static class WindowIdentity
{
    private const uint Relaunch = 2, Icon = 3, DisplayName = 4, Id = 5;

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private readonly struct PropertyKey(uint id)
    {
        public readonly Guid Format = new("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3");
        public readonly uint Number = id;
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct PropVariant
    {
        [FieldOffset(0)] internal ushort Type;
        [FieldOffset(8)] internal nint Value;
    }

    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        void GetCount(out uint count);
        void GetAt(uint index, out PropertyKey key);
        void GetValue(in PropertyKey key, out PropVariant value);
        void SetValue(in PropertyKey key, in PropVariant value);
        void Commit();
    }

    [DllImport("shell32.dll", PreserveSig = false)]
    private static extern void SHGetPropertyStoreForWindow(nint hwnd, in Guid iid, out IPropertyStore store);

    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(ref PropVariant value);

    private static void Write(IPropertyStore store, uint key, string? text)
    {
        var value = new PropVariant();
        if (text != null)
        {
            value.Type = (ushort)VarEnum.VT_LPWSTR;
            value.Value = Marshal.StringToCoTaskMemUni(text);
        }
        try { store.SetValue(new PropertyKey(key), value); }
        finally { PropVariantClear(ref value); }
    }

    private static string? ReadId(IPropertyStore store)
    {
        store.GetValue(new PropertyKey(Id), out var value);
        try { return value.Type == (ushort)VarEnum.VT_LPWSTR ? Marshal.PtrToStringUni(value.Value) : null; }
        finally { PropVariantClear(ref value); }
    }

    internal static string? Shortcut(string path, string? identity = null)
    {
        var type = Type.GetTypeFromCLSID(new Guid("00021401-0000-0000-C000-000000000046"), true)!;
        var file = (IPersistFile)Activator.CreateInstance(type)!;
        try
        {
            file.Load(path, identity == null ? 0 : 2);
            var store = (IPropertyStore)file;
            if (identity == null) return ReadId(store);
            Write(store, Id, identity);
            store.Commit();
            file.Save(path, true);
            return identity;
        }
        finally { Marshal.ReleaseComObject(file); }
    }

    internal static string? Read(nint handle)
    {
        SHGetPropertyStoreForWindow(handle, typeof(IPropertyStore).GUID, out var store);
        try { return ReadId(store); }
        finally { Marshal.ReleaseComObject(store); }
    }

    internal static void Set(nint handle, string? identity, string? name, string? command, string? icon)
    {
        try
        {
            SHGetPropertyStoreForWindow(handle, typeof(IPropertyStore).GUID, out var store);
            try
            {
                Write(store, Relaunch, command);
                Write(store, DisplayName, name);
                Write(store, Icon, icon);
                // Set the group last so the shell also sees its relaunch information.
                Write(store, Id, identity);
            }
            finally { Marshal.ReleaseComObject(store); }
        }
        catch (COMException) { } // Loss of the shell must not discard edits.
    }
}
