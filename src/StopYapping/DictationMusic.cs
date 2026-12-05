using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace StopYapping;

internal sealed class DictationMusic(
    ISampleProvider microphone, Func<ISampleProvider> restartTrack, TimeProvider clock,
    double fadeSeconds = Preferences.DefaultMusicFadeSeconds, double musicGain = Preferences.DefaultMusicGain) : ISampleProvider
{
    internal const int StartDelaySeconds = 5;
    private static readonly TimeSpan StartDelay = TimeSpan.FromSeconds(StartDelaySeconds);
    private const long Idle = long.MinValue;
    private readonly double fadeInStep = musicGain / Math.Max(1, microphone.WaveFormat.SampleRate * fadeSeconds);
    private readonly double fadeOutStep = musicGain / Math.Max(1, microphone.WaveFormat.SampleRate * fadeSeconds * 0.8);
    private long startedAt = Idle;
    private float[] samples = [];
    private ISampleProvider? music;
    private double level;
    private Exception? failure;

    public WaveFormat WaveFormat => microphone.WaveFormat;
    public Exception? Failure => Volatile.Read(ref failure);

    public void SetDictating(bool value)
    {
        if (value != (Volatile.Read(ref startedAt) != Idle))
            Volatile.Write(ref startedAt, value ? clock.GetTimestamp() : Idle);
    }

    public int Read(float[] buffer, int offset, int count)
    {
        int read = microphone.Read(buffer, offset, count);
        long start = Volatile.Read(ref startedAt);
        bool play = start != Idle && clock.GetElapsedTime(start) >= StartDelay;
        if (read == 0 || Failure is not null || (!play && level == 0))
            return read;

        int channels = WaveFormat.Channels;
        int musicSamples = play ? read : Math.Min(read, (int)Math.Ceiling(level / fadeOutStep) * channels);
        int received;
        try
        {
            music ??= restartTrack();
            if (samples.Length < musicSamples)
                samples = new float[musicSamples];
            received = music.Read(samples, 0, musicSamples);
        }
        catch (Exception error)
        {
            Volatile.Write(ref failure, error);
            return read;
        }

        if (received == 0 && musicSamples > 0)
        {
            Volatile.Write(ref failure, new IOException("The music file returned no audio."));
            return read;
        }

        for (int i = 0; i < musicSamples; i += channels)
        {
            level = play ? Math.Min(musicGain, level + fadeInStep) : Math.Max(0, level - fadeOutStep);
            for (int channel = 0; channel < channels && i + channel < received; channel++)
            {
                int sample = i + channel;
                buffer[offset + sample] = Math.Clamp(buffer[offset + sample] + samples[sample] * (float)level, -1, 1);
            }
        }

        if (!play && level <= fadeOutStep)
        {
            level = 0;
            music = null;
        }
        return read;
    }
}

internal sealed class LoopingMusicFile : IWaveProvider, IDisposable
{
    private readonly MediaFoundationReader reader;

    public LoopingMusicFile(string path)
    {
        string file = Path.GetFullPath(path);
        if (!File.Exists(file))
            throw new FileNotFoundException("The selected music file is missing.");
        reader = new MediaFoundationReader(file);
    }

    public WaveFormat WaveFormat => reader.WaveFormat;

    public ISampleProvider Restart(WaveFormat target)
    {
        reader.Position = 0;
        ISampleProvider source = this.ToSampleProvider();
        if (source.WaveFormat.Channels == 2 && target.Channels == 1)
            source = new StereoToMonoSampleProvider(source) { LeftVolume = 0.5f, RightVolume = 0.5f };
        else if (source.WaveFormat.Channels != target.Channels)
            source = new MultiplexingSampleProvider([source], target.Channels);

        return source.WaveFormat.SampleRate == target.SampleRate
            ? source : new WdlResamplingSampleProvider(source, target.SampleRate);
    }

    public int Read(byte[] buffer, int offset, int count)
    {
        int total = 0;
        bool rewound = false;
        while (total < count)
        {
            int read = reader.Read(buffer, offset + total, count - total);
            if (read > 0)
            {
                total += read;
                rewound = false;
                continue;
            }

            if (rewound)
                break;
            reader.Position = 0;
            rewound = true;
        }
        return total;
    }

    public void Dispose() => reader.Dispose();
}
