using System.Runtime.InteropServices;

namespace FloatingMediaController.Interop;

/// <summary>Adds or removes a window's taskbar button directly (ITaskbarList), without hiding the window.</summary>
internal static class Taskbar
{
    private static ITaskbarList? _list;

    public static void Set(IntPtr hwnd, bool visible)
    {
        try
        {
            if (_list is null)
            {
                _list = (ITaskbarList)new TaskbarListClass();
                _list.HrInit();
            }

            if (visible)
            {
                _list.AddTab(hwnd);
            }
            else
            {
                _list.DeleteTab(hwnd);
            }
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException)
        {
            // Explorer not running (or restarting): the window still minimizes; restoring works from the hotkey/tray.
            _list = null;
        }
    }

    [ComImport]
    [Guid("56FDF342-FD6D-11d0-958A-006097C9A090")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ITaskbarList
    {
        void HrInit();

        void AddTab(IntPtr hwnd);

        void DeleteTab(IntPtr hwnd);

        void ActivateTab(IntPtr hwnd);

        void SetActiveAlt(IntPtr hwnd);
    }

    [ComImport]
    [Guid("56FDF344-FD6D-11d0-958A-006097C9A090")]
    [ClassInterface(ClassInterfaceType.None)]
    private class TaskbarListClass
    {
    }
}
