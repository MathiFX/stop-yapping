using NAudio.CoreAudioApi;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace StopYapping;

internal sealed class VowenMicActivity
{
    private string? lastPath;
    private long nextRead;
    private bool? active;

    public bool? Read(string recorderPath)
    {
        long now = Environment.TickCount64;
        if (recorderPath == lastPath && now < nextRead)
            return active;

        lastPath = recorderPath;
        nextRead = now + 100;
        try { active = IsCapturing(recorderPath); }
        catch (Exception error) when (error is COMException or InvalidOperationException or Win32Exception)
        {
            active = null;
        }
        return active;
    }

    private static bool IsCapturing(string recorderPath)
    {
        var recorderIds = new HashSet<uint>();
        Process[] processes = Process.GetProcessesByName("audio-recorder");
        try
        {
            foreach (Process recorder in processes)
            {
                if (string.Equals(recorder.MainModule?.FileName, recorderPath, StringComparison.OrdinalIgnoreCase))
                    recorderIds.Add((uint)recorder.Id);
            }
        }
        finally
        {
            foreach (Process recorder in processes)
                recorder.Dispose();
        }

        if (recorderIds.Count == 0)
            return false;

        using var devices = new MMDeviceEnumerator();
        MMDevice[] microphones = devices.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active).ToArray();
        try
        {
            foreach (MMDevice microphone in microphones)
            {
                var sessions = microphone.AudioSessionManager.Sessions;
                for (int i = 0; i < sessions.Count; i++)
                {
                    using var session = sessions[i];
                    if (session.State == NAudio.CoreAudioApi.Interfaces.AudioSessionState.AudioSessionStateActive &&
                        recorderIds.Contains(session.GetProcessID))
                        return true;
                }
            }
        }
        finally
        {
            foreach (MMDevice microphone in microphones)
                microphone.Dispose();
        }
        return false;
    }
}
