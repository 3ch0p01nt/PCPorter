using System.Runtime.InteropServices;
using System.Text;

namespace PCPorter.Migration.Target;

/// <summary>
/// The signed-in user's running Explorer desktop (spike 0.9): the desktop folder view found through the shell windows
/// (IShellWindows.FindWindowSW -> SID_STopLevelBrowser -> IShellBrowser.QueryActiveShellView -> IFolderView). Used to
/// read the desktop icon positions on the old PC, to put them back on the new one (SelectAndPositionItems: Explorer
/// saves them itself at sign-out), and to open a page unelevated as the desktop's user (IShellDispatch2.ShellExecute
/// of the desktop's own shell, so a browser never starts as an administrator). Real Windows only: the tests never call
/// it (the caller operations that use it are refused inside a test run). The COM work runs on its own STA thread.
/// </summary>
public static class ShellDesktop
{
    const int SwcDesktop = 8, SwfoNeedDispatch = 1, CsidlDesktop = 0;
    const uint SvsiPositionItem = 0x80, SvgioBackground = 0, ShgdnInFolderForParsing = 0x8001;
    static readonly Guid ShellWindowsClsid = new("9BA05972-F6A8-11CF-A442-00A0C90A8F39");
    static readonly Guid TopLevelBrowser = new("4C96BE40-915C-11CF-99D3-00AA004AE837");
    static readonly Guid ShellBrowserIid = new("000214E2-0000-0000-C000-000000000046");
    static readonly Guid ShellFolderIid = new("000214E6-0000-0000-C000-000000000046");
    static readonly Guid DispatchIid = new("00020400-0000-0000-C000-000000000046");

    /// <summary>The desktop's icons by their parsing name in the folder ("Report.docx", "Google Chrome.lnk", "::{GUID}") and position.</summary>
    /// <exception cref="InvalidOperationException">No desktop view (Explorer is not running, or not as this desktop's user).</exception>
    public static IReadOnlyList<(string Name, int X, int Y)> ReadIcons() => Sta(() =>
    {
        var (view, folder) = Desktop();
        var list = new List<(string, int, int)>();
        foreach (var (pidl, name) in Items(view, folder))
            try
            {
                if (view.GetItemPosition(pidl, out var pt) == 0) list.Add((name, pt.X, pt.Y));
            }
            finally { Marshal.FreeCoTaskMem(pidl); }
        return (IReadOnlyList<(string, int, int)>)list;
    });

    /// <summary>Moves each named icon that is on the desktop to its position; returns how many were placed.</summary>
    /// <exception cref="InvalidOperationException">No desktop view, auto-arrange is on, or Explorer refused.</exception>
    public static int PositionIcons(IReadOnlyList<(string Name, int X, int Y)> icons) => Sta(() =>
    {
        var (view, folder) = Desktop();
        if (view.GetAutoArrange() == 0) throw new InvalidOperationException("The desktop arranges its icons by itself (View > Auto arrange icons is on), so they were not moved.");
        var wanted = icons.GroupBy(i => i.Name, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var pidls = new List<IntPtr>();
        var points = new List<Point>();
        try
        {
            foreach (var (pidl, name) in Items(view, folder))
            {
                if (wanted.TryGetValue(name, out var icon)) { pidls.Add(pidl); points.Add(new Point { X = icon.X, Y = icon.Y }); }
                else Marshal.FreeCoTaskMem(pidl);
            }
            if (pidls.Count == 0) return 0;
            int hr = view.SelectAndPositionItems((uint)pidls.Count, [.. pidls], [.. points], SvsiPositionItem);
            if (hr != 0) throw new InvalidOperationException($"Explorer did not move the desktop icons (0x{hr:X8}).");
            return pidls.Count;
        }
        finally { foreach (var p in pidls) Marshal.FreeCoTaskMem(p); }
    });

    /// <summary>Opens a file, page or program with arguments as the desktop's user, unelevated (Explorer starts it).</summary>
    /// <exception cref="InvalidOperationException">No desktop to start it from.</exception>
    public static void Open(string file, string? arguments) => Sta(() =>
    {
        var browser = Browser();
        if (browser.QueryActiveShellView(out var viewObject) != 0 || viewObject is not IShellView view)
            throw new InvalidOperationException("The desktop is not available to open the page.");
        var iid = DispatchIid;
        if (view.GetItemObject(SvgioBackground, ref iid, out var background) != 0 || background is null)
            throw new InvalidOperationException("The desktop is not available to open the page.");
        dynamic shell = ((dynamic)background).Application;
        shell.ShellExecute(file, arguments ?? "", "", "open", 1);
        return 0;
    });

    static (IFolderView View, IShellFolder Folder) Desktop()
    {
        var browser = Browser();
        if (browser.QueryActiveShellView(out var viewObject) != 0 || viewObject is not IFolderView view)
            throw new InvalidOperationException("The desktop's icons are not available (Explorer is not running for this user).");
        var iid = ShellFolderIid;
        if (view.GetFolder(ref iid, out var folderObject) != 0 || folderObject is not IShellFolder folder)
            throw new InvalidOperationException("The desktop folder is not available.");
        return (view, folder);
    }

    static IShellBrowser Browser()
    {
        var type = Type.GetTypeFromCLSID(ShellWindowsClsid) ?? throw new InvalidOperationException("The shell windows are not available.");
        var windows = (IShellWindows)(Activator.CreateInstance(type) ?? throw new InvalidOperationException("The shell windows are not available."));
        object location = CsidlDesktop, root = null!;
        var desktop = windows.FindWindowSW(ref location, ref root, SwcDesktop, out _, SwfoNeedDispatch);
        if (desktop is not IServiceProvider provider) throw new InvalidOperationException("Explorer's desktop window was not found (is Explorer running?).");
        Guid service = TopLevelBrowser, iid = ShellBrowserIid;
        if (provider.QueryService(ref service, ref iid, out var b) != 0 || b is not IShellBrowser browser)
            throw new InvalidOperationException("Explorer's desktop did not answer.");
        return browser;
    }

    /// <summary>Each item of the view with its parsing name; the caller frees each pidl.</summary>
    static IEnumerable<(IntPtr Pidl, string Name)> Items(IFolderView view, IShellFolder folder)
    {
        if (view.ItemCount(2 /* SVGIO_ALLVIEW */, out int count) != 0) yield break;
        for (int i = 0; i < Math.Min(count, 5000); i++)
        {
            if (view.Item(i, out var pidl) != 0 || pidl == IntPtr.Zero) continue;
            string? name = null;
            if (folder.GetDisplayNameOf(pidl, ShgdnInFolderForParsing, out var ret) == 0)
            {
                var sb = new StringBuilder(520);
                if (StrRetToBuf(ref ret, pidl, sb, (uint)sb.Capacity) == 0) name = sb.ToString();
            }
            if (name is null) { Marshal.FreeCoTaskMem(pidl); continue; }
            yield return (pidl, name);
        }
    }

    static T Sta<T>(Func<T> work)
    {
        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA) return work();
        T result = default!;
        Exception? failed = null;
        var t = new Thread(() =>
        {
            try { result = work(); }
            catch (Exception e) { failed = e; }
        }) { IsBackground = true, Name = "PCPorter shell desktop" };
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        if (!t.Join(TimeSpan.FromSeconds(60))) throw new InvalidOperationException("Explorer did not answer within a minute.");
        if (failed is COMException com) throw new InvalidOperationException($"Explorer refused: {com.Message}", com);
        if (failed is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failed);
        return result;
    }

    [StructLayout(LayoutKind.Sequential)] struct Point { public int X, Y; }

    [StructLayout(LayoutKind.Explicit, Size = 272)] struct StrRet { [FieldOffset(0)] public uint Type; }

    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode, EntryPoint = "StrRetToBufW")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern int StrRetToBuf(ref StrRet ret, IntPtr pidl, StringBuilder buffer, uint size);

    [ComImport, Guid("85CB6900-4D95-11CF-960C-0080C7F4EE85"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
    interface IShellWindows
    {
        int Count { get; }
        [return: MarshalAs(UnmanagedType.IDispatch)] object Item(object index);
        [return: MarshalAs(UnmanagedType.IUnknown)] object NewEnum();
        void Register([MarshalAs(UnmanagedType.IDispatch)] object window, int hwnd, int swClass, out int cookie);
        void RegisterPending(int threadId, ref object location, ref object root, int swClass, out int cookie);
        void Revoke(int cookie);
        void OnNavigate(int cookie, ref object location);
        void OnActivated(int cookie, [MarshalAs(UnmanagedType.VariantBool)] bool active);
        [return: MarshalAs(UnmanagedType.IDispatch)] object FindWindowSW(ref object location, ref object root, int swClass, out int hwnd, int options);
        void OnCreated(int cookie, [MarshalAs(UnmanagedType.IUnknown)] object unknown);
        void ProcessAttachDetach([MarshalAs(UnmanagedType.VariantBool)] bool attach);
    }

    [ComImport, Guid("6D5140C1-7436-11CE-8034-00AA006009FA"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IServiceProvider
    {
        [PreserveSig] int QueryService(ref Guid service, ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out object obj);
    }

    [ComImport, Guid("000214E2-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IShellBrowser
    {
        [PreserveSig] int GetWindow(out IntPtr hwnd);
        [PreserveSig] int ContextSensitiveHelp(int enter);
        [PreserveSig] int InsertMenusSB(IntPtr menu, IntPtr widths);
        [PreserveSig] int SetMenuSB(IntPtr menu, IntPtr shared, IntPtr hwnd);
        [PreserveSig] int RemoveMenusSB(IntPtr menu);
        [PreserveSig] int SetStatusTextSB(IntPtr text);
        [PreserveSig] int EnableModelessSB(int enable);
        [PreserveSig] int TranslateAcceleratorSB(IntPtr msg, ushort id);
        [PreserveSig] int BrowseObject(IntPtr pidl, uint flags);
        [PreserveSig] int GetViewStateStream(uint mode, out IntPtr stream);
        [PreserveSig] int GetControlWindow(uint id, out IntPtr hwnd);
        [PreserveSig] int SendControlMsg(uint id, uint msg, IntPtr w, IntPtr l, out IntPtr result);
        [PreserveSig] int QueryActiveShellView([MarshalAs(UnmanagedType.Interface)] out object view);
        [PreserveSig] int OnViewWindowActive(IntPtr view);
        [PreserveSig] int SetToolbarItems(IntPtr buttons, uint count, uint flags);
    }

    [ComImport, Guid("000214E3-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IShellView
    {
        [PreserveSig] int GetWindow(out IntPtr hwnd);
        [PreserveSig] int ContextSensitiveHelp(int enter);
        [PreserveSig] int TranslateAccelerator(IntPtr msg);
        [PreserveSig] int EnableModeless(int enable);
        [PreserveSig] int UIActivate(uint state);
        [PreserveSig] int Refresh();
        [PreserveSig] int CreateViewWindow(IntPtr previous, IntPtr settings, IntPtr browser, IntPtr rect, out IntPtr hwnd);
        [PreserveSig] int DestroyViewWindow();
        [PreserveSig] int GetCurrentInfo(IntPtr settings);
        [PreserveSig] int AddPropertySheetPages(uint reserved, IntPtr add, IntPtr lparam);
        [PreserveSig] int SaveViewState();
        [PreserveSig] int SelectItem(IntPtr pidl, uint flags);
        [PreserveSig] int GetItemObject(uint item, ref Guid riid, [MarshalAs(UnmanagedType.IDispatch)] out object obj);
    }

    [ComImport, Guid("CDE725B0-CCC9-4519-917E-325D72FAB4CE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IFolderView
    {
        [PreserveSig] int GetCurrentViewMode(out uint mode);
        [PreserveSig] int SetCurrentViewMode(uint mode);
        [PreserveSig] int GetFolder(ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out object folder);
        [PreserveSig] int Item(int index, out IntPtr pidl);
        [PreserveSig] int ItemCount(uint flags, out int count);
        [PreserveSig] int Items(uint flags, ref Guid riid, out IntPtr items);
        [PreserveSig] int GetSelectionMarkedItem(out int item);
        [PreserveSig] int GetFocusedItem(out int item);
        [PreserveSig] int GetItemPosition(IntPtr pidl, out Point point);
        [PreserveSig] int GetSpacing(ref Point point);
        [PreserveSig] int GetDefaultSpacing(out Point point);
        /// <returns>S_OK (0) when auto-arrange is on, S_FALSE when it is off.</returns>
        [PreserveSig] int GetAutoArrange();
        [PreserveSig] int SelectItem(int item, uint flags);
        [PreserveSig] int SelectAndPositionItems(uint count, [MarshalAs(UnmanagedType.LPArray)] IntPtr[] pidls, [MarshalAs(UnmanagedType.LPArray)] Point[] points, uint flags);
    }

    [ComImport, Guid("000214E6-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IShellFolder
    {
        [PreserveSig] int ParseDisplayName(IntPtr hwnd, IntPtr bindContext, [MarshalAs(UnmanagedType.LPWStr)] string name, out uint eaten, out IntPtr pidl, ref uint attributes);
        [PreserveSig] int EnumObjects(IntPtr hwnd, uint flags, out IntPtr list);
        [PreserveSig] int BindToObject(IntPtr pidl, IntPtr bindContext, ref Guid riid, out IntPtr obj);
        [PreserveSig] int BindToStorage(IntPtr pidl, IntPtr bindContext, ref Guid riid, out IntPtr obj);
        [PreserveSig] int CompareIDs(IntPtr lparam, IntPtr pidl1, IntPtr pidl2);
        [PreserveSig] int CreateViewObject(IntPtr owner, ref Guid riid, out IntPtr obj);
        [PreserveSig] int GetAttributesOf(uint count, IntPtr pidls, ref uint attributes);
        [PreserveSig] int GetUIObjectOf(IntPtr owner, uint count, IntPtr pidls, ref Guid riid, IntPtr reserved, out IntPtr obj);
        [PreserveSig] int GetDisplayNameOf(IntPtr pidl, uint flags, out StrRet name);
        [PreserveSig] int SetNameOf(IntPtr owner, IntPtr pidl, [MarshalAs(UnmanagedType.LPWStr)] string name, uint flags, out IntPtr newPidl);
    }
}
