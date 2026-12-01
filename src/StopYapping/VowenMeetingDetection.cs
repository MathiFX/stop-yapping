using NAudio.CoreAudioApi;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace StopYapping;

internal enum MeetingDetectionInput { WindowsDefault, Cable, Custom }

internal static class VowenMeetingDetection
{
    private const string ListenerName = "windows-mic-listener";

    public static MeetingDetectionInput Read() => Configure(null);

    public static MeetingDetectionInput UseCable(bool enabled) => Configure(enabled);

    private static MeetingDetectionInput Configure(bool? useCable)
    {
        using Process listener = FindListener();
        using var policy = new CapturePolicy();
        int pid = listener.Id;
        string? current = policy.Read(pid);
        MeetingDetectionInput input = Classify(current);

        if (useCable is not bool enabled)
            return input;
        if (input == MeetingDetectionInput.Custom)
            throw new InvalidOperationException("Vowen's detector already has a custom Windows input.");
        if (enabled == (input == MeetingDetectionInput.Cable))
            return input;

        string? target = null;
        if (enabled)
        {
            AudioEndpoint? cable = AudioRoute.List(DataFlow.Capture).FirstOrDefault(IsCableOutput);
            if (cable is null)
                throw new InvalidOperationException("Enable CABLE Output in Windows sound settings and try again.");
            target = DevicePath(cable.Id);
        }

        policy.Write(pid, target);
        if (!SameEndpoint(policy.Read(pid), target))
            throw new InvalidOperationException("Windows could not confirm the change. Check the setting again.");
        return enabled ? MeetingDetectionInput.Cable : MeetingDetectionInput.WindowsDefault;
    }

    private static MeetingDetectionInput Classify(string? current)
    {
        if (current is null)
            return MeetingDetectionInput.WindowsDefault;
        bool usesCable = AudioRoute.List(DataFlow.Capture, DeviceState.All)
            .Any(endpoint => IsCableOutput(endpoint) && SameEndpoint(current, DevicePath(endpoint.Id)));
        return usesCable ? MeetingDetectionInput.Cable : MeetingDetectionInput.Custom;
    }

    private static bool IsCableOutput(AudioEndpoint endpoint) =>
        AudioRoute.IsCable(endpoint) && endpoint.Name.StartsWith("CABLE Output", StringComparison.OrdinalIgnoreCase);

    private static string DevicePath(string id) =>
        @"\\?\SWD#MMDEVAPI#" + id + "#{2eef81be-33fa-4800-9670-1cd474972c3f}";

    private static bool SameEndpoint(string? first, string? second) =>
        string.Equals(first, second, StringComparison.OrdinalIgnoreCase);

    private static Process FindListener()
    {
        string path = GetListenerPath();
        Process? match = null;
        Process[] listeners = Process.GetProcessesByName(ListenerName);
        try
        {
            foreach (Process listener in listeners)
            {
                try
                {
                    // Keep the process handle open from path verification through the audio policy call.
                    _ = listener.SafeHandle;
                    if (!string.Equals(listener.MainModule?.FileName, path, StringComparison.OrdinalIgnoreCase))
                        continue;
                    match = listener;
                    return listener;
                }
                catch (Exception error) when (error is Win32Exception or InvalidOperationException)
                {
                    // The detector can exit while Vowen is reloading.
                }
            }
        }
        finally
        {
            foreach (Process listener in listeners)
            {
                if (listener != match)
                    listener.Dispose();
            }
        }

        throw new InvalidOperationException("Turn on Meeting detection in Vowen, then check again.");
    }

    private static string GetListenerPath()
    {
        try
        {
            using var file = new FileStream(Program.DiscoveryPath, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            using var discovery = JsonDocument.Parse(file);
            if (discovery.RootElement.ValueKind == JsonValueKind.Object &&
                discovery.RootElement.TryGetProperty("pid", out JsonElement value) &&
                value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int pid) && pid > 0)
            {
                using var vowen = Process.GetProcessById(pid);
                string? executable = vowen.MainModule?.FileName;
                if (executable is not null &&
                    string.Equals(Path.GetFileName(executable), "Vowen.exe", StringComparison.OrdinalIgnoreCase))
                    return Path.Combine(Path.GetDirectoryName(executable)!, "resources", "bin", ListenerName + ".exe");
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException
            or ArgumentException or Win32Exception or InvalidOperationException)
        {
            // Discovery becomes available when the local CLI starts.
        }
        throw new InvalidOperationException("Open Vowen and enable its local CLI integration.");
    }

    private sealed class CapturePolicy : IDisposable
    {
        // Windows 11 uses a private WinRT interface for the per-application audio preferences.
        private static readonly Guid InterfaceId = new("ab3d4648-e242-459f-b02f-541c70306324");
        private const int SetEndpointSlot = 25;
        private const int GetEndpointSlot = 26;
        private const int EndpointNotFound = unchecked((int)0x80070490);
        private readonly nint factory;

        public CapturePolicy()
        {
            CheckResult(RoInitialize(0)); // WinForms runs on an STA.
            try
            {
                nint className = CreateString("Windows.Media.Internal.AudioPolicyConfig");
                try { CheckResult(RoGetActivationFactory(className, InterfaceId, out factory)); }
                finally { WindowsDeleteString(className); }
            }
            catch
            {
                RoUninitialize();
                throw;
            }
        }

        public string? Read(int pid)
        {
            var getEndpoint = Method<GetEndpoint>(GetEndpointSlot);
            int result = getEndpoint(factory, pid, DataFlow.Capture, Role.Console, out nint value);
            try
            {
                if (result == EndpointNotFound)
                    return null;
                CheckResult(result);
                return value == 0 ? null : Marshal.PtrToStringUni(WindowsGetStringRawBuffer(value, out _));
            }
            finally { WindowsDeleteString(value); }
        }

        public void Write(int pid, string? endpoint)
        {
            var setEndpoint = Method<SetEndpoint>(SetEndpointSlot);
            nint value = endpoint is null ? 0 : CreateString(endpoint);
            try { CheckResult(setEndpoint(factory, pid, DataFlow.Capture, Role.Console, value)); }
            finally { WindowsDeleteString(value); }
        }

        public void Dispose()
        {
            Marshal.Release(factory);
            RoUninitialize();
        }

        private T Method<T>(int slot) where T : Delegate =>
            Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(factory), slot * IntPtr.Size));

        private static nint CreateString(string value)
        {
            CheckResult(WindowsCreateString(value, value.Length, out nint result));
            return result;
        }

        private static void CheckResult(int result)
        {
            if (result < 0)
                throw new COMException("The Windows per-app audio preference call failed.", result);
        }

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int GetEndpoint(nint factory, int pid, DataFlow flow, Role role, out nint value);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int SetEndpoint(nint factory, int pid, DataFlow flow, Role role, nint value);

        [DllImport("combase.dll", ExactSpelling = true)]
        private static extern int RoInitialize(uint mode);
        [DllImport("combase.dll", ExactSpelling = true)]
        private static extern void RoUninitialize();
        [DllImport("combase.dll", ExactSpelling = true)]
        private static extern int RoGetActivationFactory(nint className, in Guid iid, out nint factory);
        [DllImport("combase.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
        private static extern int WindowsCreateString(string value, int length, out nint result);
        [DllImport("combase.dll", ExactSpelling = true)]
        private static extern nint WindowsGetStringRawBuffer(nint value, out uint length);
        [DllImport("combase.dll", ExactSpelling = true)]
        private static extern int WindowsDeleteString(nint value);
    }
}
