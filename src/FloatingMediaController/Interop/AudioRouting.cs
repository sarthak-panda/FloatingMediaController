using System.Runtime.InteropServices;
using FloatingMediaController.Infrastructure;

namespace FloatingMediaController.Interop;

/// <summary>
/// Chooses the output device for all of Windows, or for one app, as the Windows sound settings do. Windows has no
/// documented API for either, so this uses the interfaces its own settings (and apps such as EarTrumpet) use. They
/// can change with a Windows update: every call checks its result and reports failure instead of throwing.
/// </summary>
internal static class AudioRouting
{
    // The "default device" and the "default multimedia device". The communications default (calls) is left alone.
    private static readonly ERole[] s_roles = [ERole.Multimedia, ERole.Console];

    /// <summary>Makes a device the one everything plays on, apart from apps that were given their own.</summary>
    public static bool SetDefaultDevice(string deviceId)
    {
        try
        {
            var policy = (IPolicyConfig)new PolicyConfigClient();
            var ok = true;
            foreach (var role in s_roles)
            {
                var hr = policy.SetDefaultEndpoint(deviceId, role);
                if (hr < 0)
                {
                    Log.Info($"SetDefaultEndpoint({role}) hr=0x{hr:X8}");
                    ok = false;
                }
            }

            return ok;
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Changing the default output device failed");
            return false;
        }
    }

    /// <summary>The device an app was sent to, or null when it follows the Windows default (or it can't be read).</summary>
    public static string? GetAppDevice(uint processId)
    {
        string? device = null;
        WithFactory(factory =>
        {
            var get = Method<GetPersistedEndpoint>(factory, GetSlot);
            var hr = get(factory, processId, EDataFlow.Render, ERole.Multimedia, out var text);
            if (hr >= 0)
            {
                device = FromPolicyId(ReadAndFree(text));
            }

            return hr;
        });
        return device;
    }

    /// <summary>Sends an app's sound to a device; null: back to the Windows default. Windows remembers it per app.</summary>
    public static bool SetAppDevice(IReadOnlyCollection<uint> processIds, string? deviceId)
    {
        if (processIds.Count == 0)
        {
            return false;
        }

        return WithFactory(factory =>
        {
            var set = Method<SetPersistedEndpoint>(factory, SetSlot);
            var text = IntPtr.Zero; // a null HSTRING is the empty string: no device of its own
            if (deviceId is not null)
            {
                var id = ToPolicyId(deviceId);
                var created = WindowsCreateString(id, (uint)id.Length, out text);
                if (created < 0)
                {
                    return created;
                }
            }

            try
            {
                var result = 0;
                foreach (var pid in processIds)
                {
                    foreach (var role in s_roles)
                    {
                        var hr = set(factory, pid, EDataFlow.Render, role, text);
                        result = hr < 0 ? hr : result;
                    }
                }

                return result;
            }
            finally
            {
                WindowsDeleteString(text);
            }
        });
    }

    // Per-app devices are stored as device interface paths around the plain endpoint id.
    private const string PolicyPrefix = @"\\?\SWD#MMDEVAPI#";
    private const string RenderSuffix = "#{e6327cad-dcec-4949-ae8a-991e976a79d2}";

    internal static string ToPolicyId(string deviceId) => PolicyPrefix + deviceId + RenderSuffix;

    internal static string? FromPolicyId(string? policyId)
    {
        if (string.IsNullOrEmpty(policyId))
        {
            return null;
        }

        var id = policyId;
        if (id.StartsWith(PolicyPrefix, StringComparison.OrdinalIgnoreCase))
        {
            id = id[PolicyPrefix.Length..];
        }

        return id.EndsWith(RenderSuffix, StringComparison.OrdinalIgnoreCase) ? id[..^RenderSuffix.Length] : id;
    }

    // ---------------------------------------------------------------- Windows.Media.Internal.AudioPolicyConfig

    private const string FactoryClass = "Windows.Media.Internal.AudioPolicyConfig";
    private static readonly Guid s_factory = new("ab3d4648-e242-459f-b02f-541c70306324"); // Windows 11, Windows 10 21H2
    private static readonly Guid s_factoryOlder = new("2a59116d-6c4f-45e0-a74f-707e3fef9258"); // Windows 10 before that

    // .NET no longer marshals WinRT (IInspectable) interfaces, so the two methods are called by their place in the
    // table: 6 for IInspectable, 19 that are not needed here, then these.
    private const int SetSlot = 25;
    private const int GetSlot = 26;

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int SetPersistedEndpoint(IntPtr self, uint processId, EDataFlow flow, ERole role, IntPtr deviceId);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetPersistedEndpoint(IntPtr self, uint processId, EDataFlow flow, ERole role, out IntPtr deviceId);

    private static T Method<T>(IntPtr instance, int slot)
        where T : Delegate =>
        Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(instance), slot * IntPtr.Size));

    private static bool WithFactory(Func<IntPtr, int> use)
    {
        var name = IntPtr.Zero;
        var factory = IntPtr.Zero;
        try
        {
            var hr = WindowsCreateString(FactoryClass, (uint)FactoryClass.Length, out name);
            foreach (var iid in new[] { s_factory, s_factoryOlder })
            {
                if (factory == IntPtr.Zero && name != IntPtr.Zero)
                {
                    var wanted = iid;
                    hr = RoGetActivationFactory(name, ref wanted, out factory);
                }
            }

            if (hr >= 0 && factory != IntPtr.Zero)
            {
                hr = use(factory);
            }

            if (hr < 0)
            {
                Log.Info($"Per-app output device: hr=0x{hr:X8}");
            }

            return hr >= 0;
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Per-app output device failed");
            return false;
        }
        finally
        {
            if (factory != IntPtr.Zero)
            {
                Marshal.Release(factory);
            }

            WindowsDeleteString(name);
        }
    }

    private static string? ReadAndFree(IntPtr text)
    {
        if (text == IntPtr.Zero)
        {
            return null;
        }

        var buffer = WindowsGetStringRawBuffer(text, out var length);
        var value = Marshal.PtrToStringUni(buffer, (int)length);
        WindowsDeleteString(text);
        return value;
    }

    [DllImport("combase.dll")]
    private static extern int RoGetActivationFactory(IntPtr classId, ref Guid iid, out IntPtr factory);

    [DllImport("combase.dll", CharSet = CharSet.Unicode)]
    private static extern int WindowsCreateString(string source, uint length, out IntPtr text);

    [DllImport("combase.dll")]
    private static extern int WindowsDeleteString(IntPtr text);

    [DllImport("combase.dll")]
    private static extern IntPtr WindowsGetStringRawBuffer(IntPtr text, out uint length);

    // ---------------------------------------------------------------- IPolicyConfig

    [ComImport]
    [Guid("870af99c-171d-4f9e-af0d-e63df40c2bc9")]
    private class PolicyConfigClient
    {
    }

    /// <summary>Only <see cref="SetDefaultEndpoint"/> is used; the ten before it just hold their place in the table.</summary>
    [ComImport]
    [Guid("f8679f50-850a-41cf-9c72-430f290290c8")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPolicyConfig
    {
        void GetMixFormat();

        void GetDeviceFormat();

        void ResetDeviceFormat();

        void SetDeviceFormat();

        void GetProcessingPeriod();

        void SetProcessingPeriod();

        void GetShareMode();

        void SetShareMode();

        void GetPropertyValue();

        void SetPropertyValue();

        [PreserveSig]
        int SetDefaultEndpoint([MarshalAs(UnmanagedType.LPWStr)] string deviceId, ERole role);
    }
}
