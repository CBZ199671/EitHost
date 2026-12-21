using System.Runtime.InteropServices;
using EitHost.App.Localization;
using Microsoft.Win32.SafeHandles;

namespace EitHost.App;

// Power requests belong to a handle, so a run can finish on a different thread.
// The display may still turn off and an explicit sleep request still takes precedence.
internal sealed class AcquisitionPowerRequest : IDisposable
{
    private const uint SystemRequired = 1;
    private readonly SafeFileHandle handle;

    private AcquisitionPowerRequest(SafeFileHandle handle) => this.handle = handle;

    internal static AcquisitionPowerRequest? TryAcquire(Action<string> diagnostic)
    {
        var reason = new ReasonContext
        {
            Flags = 1, // POWER_REQUEST_CONTEXT_SIMPLE_STRING
            Text = UiLanguageContext.Localize("EitHost 正在采集和保存数据。")
        };
        var request = PowerCreateRequest(ref reason);
        if (!request.IsInvalid && PowerSetRequest(request, SystemRequired))
            return new AcquisitionPowerRequest(request);

        var error = Marshal.GetLastWin32Error();
        request.Dispose();
        diagnostic($"EitHost 未能请求阻止自动睡眠，Windows 错误码 {error}。");
        return null;
    }

    public void Dispose()
    {
        if (handle.IsClosed) return;
        try { _ = PowerClearRequest(handle, SystemRequired); }
        finally { handle.Dispose(); }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ReasonContext
    {
        public uint Version;
        public uint Flags;
        [MarshalAs(UnmanagedType.LPWStr)] public string Text;
        // Remainder of the REASON_CONTEXT union (detailed reason).
        public uint ReasonId;
        public uint StringCount;
        public nint Strings;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeFileHandle PowerCreateRequest(ref ReasonContext context);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool PowerSetRequest(SafeFileHandle request, uint type);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool PowerClearRequest(SafeFileHandle request, uint type);
}
