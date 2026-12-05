using System.ComponentModel;
using System.Diagnostics;
using System.Net.Http.Json;
using System.Net.Http.Headers;
using System.Text.Json;

namespace StopYapping;

internal enum VowenState { Unavailable, Idle, Recording }

internal sealed class VowenMonitor(string discoveryPath) : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly HttpClient http = new(new SocketsHttpHandler
    {
        UseProxy = false,
        AllowAutoRedirect = false,
        ConnectTimeout = TimeSpan.FromMilliseconds(150)
    }) { Timeout = TimeSpan.FromMilliseconds(200) };

    private readonly VowenMicActivity microphone = new();
    private Discovery? discovery;
    private string? recorderPath;

    public async Task RunAsync(Action<VowenState> publish, CancellationToken stop)
    {
        try
        {
            while (!stop.IsCancellationRequested)
            {
                VowenState state = await ReadAsync(stop).ConfigureAwait(false);
                publish(state);
                await Task.Delay(state == VowenState.Unavailable ? 100 : 25, stop).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
    }

    public async Task<VowenState> ReadAsync(CancellationToken stop)
    {
        try
        {
            if (discovery is null)
            {
                using var file = new FileStream(discoveryPath, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);
                discovery = await JsonSerializer.DeserializeAsync<Discovery>(file, JsonOptions, stop)
                    .ConfigureAwait(false);
                recorderPath = GetRecorderPath(discovery?.Pid ?? 0);
            }

            if (discovery is not { Port: > 0 and <= 65535, Token.Length: > 0 })
            {
                discovery = null;
                return VowenState.Unavailable;
            }

            using var request = new HttpRequestMessage(HttpMethod.Get,
                $"http://127.0.0.1:{discovery.Port}/v1/status");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", discovery.Token);
            using var response = await http.SendAsync(request, stop).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            var status = await response.Content.ReadFromJsonAsync<Status>(JsonOptions, stop)
                .ConfigureAwait(false);
            if (status?.Recording is bool recording)
            {
                bool meeting = status.NotesSession.ValueKind is not
                    (JsonValueKind.Undefined or JsonValueKind.Null or JsonValueKind.False);
                bool? capturing = !recording && !meeting && discovery.Pid > 0
                    ? recorderPath is string path ? microphone.Read(path) : null
                    : false;
                return ResolveState(recording, meeting, capturing);
            }
        }
        catch (OperationCanceledException) when (!stop.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException
            or HttpRequestException or JsonException or FormatException) { }

        discovery = null;
        return VowenState.Unavailable;
    }

    public void Dispose() => http.Dispose();

    internal static VowenState ResolveState(bool recording, bool meeting, bool? capturing)
    {
        if (recording)
            return VowenState.Recording;
        if (meeting || capturing == false)
            return VowenState.Idle;
        return capturing == true ? VowenState.Recording : VowenState.Unavailable;
    }

    private static string? GetRecorderPath(int pid)
    {
        if (pid <= 0)
            return null;
        try
        {
            using var app = Process.GetProcessById(pid);
            if (app.MainModule?.FileName is string executable &&
                string.Equals(Path.GetFileName(executable), "Vowen.exe", StringComparison.OrdinalIgnoreCase))
                return Path.Combine(Path.GetDirectoryName(executable)!, "resources", "bin", "audio-recorder.exe");
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or Win32Exception) { }
        return null;
    }

    private sealed record Discovery(int Port, string? Token, int Pid);
    private sealed record Status(bool? Recording, JsonElement NotesSession);
}

internal sealed class DictationProtection(TimeProvider clock)
{
    private static readonly TimeSpan ReleaseDelay = TimeSpan.FromMilliseconds(250);
    private long? idleSince;
    public bool Active { get; private set; }

    public void Observe(VowenState state)
    {
        if (state == VowenState.Recording)
            Active = true;
        if (state != VowenState.Idle || !Active)
        {
            idleSince = null;
            return;
        }

        idleSince ??= clock.GetTimestamp();
        if (clock.GetElapsedTime(idleSince.Value) >= ReleaseDelay)
            Active = false;
    }
}
