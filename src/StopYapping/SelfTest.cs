using NAudio.Wave;

namespace StopYapping;

internal static class SelfTest
{
    public static int Run()
    {
        try
        {
            _ = Preferences.Load();
            var format = new WaveFormat(8000, 16, 1);
            var gate = new DelayedMicrophone(format, 100, false);
            byte[] normal = Enumerable.Repeat((byte)12, 1600).ToArray();
            byte[] protectedSpeech = Enumerable.Repeat((byte)42, 1600).ToArray();
            byte[] read = new byte[1600];

            gate.Write(normal, normal.Length);
            gate.Read(read, 0, read.Length);
            Require(read.All(value => value == 0), "Audio escaped the initial delay.");

            gate.Write(protectedSpeech, protectedSpeech.Length);
            gate.Read(read, 0, read.Length);
            Require(read.SequenceEqual(normal), "Normal audio did not arrive after the configured delay.");

            gate.SetBlocked(true);
            gate.Write(protectedSpeech, protectedSpeech.Length);
            gate.Read(read, 0, read.Length);
            Require(read.All(value => value == 0), "Audio escaped while muted.");

            gate.SetBlocked(false);
            gate.Write(normal, normal.Length);
            gate.Read(read, 0, read.Length);
            Require(read.All(value => value == 0), "Audio queued before or during mute survived.");
            gate.Write(normal, normal.Length);
            gate.Read(read, 0, read.Length);
            Require(read.SequenceEqual(normal), "Normal audio did not resume after mute.");

            TestDictationMusic();
            TestDictationProtection();

            var missingEndpoint = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "server.json");
            using var monitor = new VowenMonitor(missingEndpoint);
            VowenState state = monitor.ReadAsync(CancellationToken.None).GetAwaiter().GetResult();
            Require(state == VowenState.Unavailable, "A missing Vowen endpoint must report an unavailable state.");

            var usbMic = new AudioEndpoint("usb", "USB microphone");
            var headset = new AudioEndpoint("headset", "Headset microphone");
            Require(AudioRoute.ChooseInput([usbMic, headset], null, "headset") == headset, "The Windows default was ignored.");
            Require(AudioRoute.ChooseInput([usbMic, headset], "usb", "headset") == usbMic, "The selected microphone was ignored.");
            Require(AudioRoute.ChooseInput([usbMic], null, "cable") == usbMic, "The only available input was ignored.");
            Require(AudioRoute.ChooseInput([usbMic, headset], null, "cable") is null, "An ambiguous source was selected.");
            Require(AudioRoute.ChooseInput([headset], "usb", "headset") is null, "A disconnected source was silently switched.");
            Console.WriteLine("Audio buffer, dictation music, microphone selection and Vowen disconnect tests passed.");
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    private static void TestDictationProtection()
    {
        var clock = new TestClock();
        var protection = new DictationProtection(clock);
        protection.Observe(VowenState.Unavailable);
        Require(!protection.Active, "An unavailable Vowen should not mute an idle microphone.");

        protection.Observe(VowenMonitor.ResolveState(recording: false, meeting: false, capturing: true));
        Require(protection.Active, "Vowen's active recorder must keep dictation private even when the API reports idle.");
        protection.Observe(VowenMonitor.ResolveState(recording: false, meeting: false, capturing: null));
        Require(protection.Active, "An unknown recorder state must not reopen an active microphone.");

        protection.Observe(VowenState.Idle);
        clock.Now = 249;
        protection.Observe(VowenState.Idle);
        Require(protection.Active, "A brief idle response must not reopen the microphone.");
        clock.Now = 250;
        protection.Observe(VowenState.Idle);
        Require(!protection.Active, "A confirmed end of dictation must reopen the microphone.");
        Require(VowenMonitor.ResolveState(recording: false, meeting: true, capturing: true) == VowenState.Idle,
            "Recording meeting notes should leave the call microphone open.");
    }

    private static void TestDictationMusic()
    {
        var clock = new TestClock();
        WaveFormat format = WaveFormat.CreateIeeeFloatWaveFormat(8000, 1);
        var gate = new DelayedMicrophone(format, 100, true);
        int trackStarts = 0;
        var music = new DictationMusic(gate.ToSampleProvider(), () =>
        {
            trackStarts++;
            return new ConstantSamples(format);
        }, clock);
        var output = new float[8000];
        byte[] speech = new float[8000].Select(_ => 0.4f).SelectMany(BitConverter.GetBytes).ToArray();

        music.SetDictating(true);
        clock.Now = 4_999;
        music.SetDictating(true);
        gate.Write(speech, speech.Length);
        music.Read(output, 0, output.Length);
        Require(trackStarts == 0 && output.All(value => value == 0), "Audio played before 5 seconds of dictation.");

        clock.Now = 5_000;
        music.Read(output, 0, output.Length);
        Require(trackStarts == 1 && output[0] < 0.001f && output[^1] > 0.10f, "Music did not fade in at 5 seconds.");
        music.Read(output, 0, output.Length);
        Require(output.All(value => value <= 0.161f), "Live microphone audio leaked into music during dictation.");

        gate.SetBlocked(false);
        music.SetDictating(false);
        gate.Write(speech, speech.Length);
        music.Read(output, 0, 7200);
        Require(output[0] > output[7199] && output[7199] > 0.4f, "Music did not fade underneath the returning microphone.");
        gate.Write(speech, speech.Length);
        music.Read(output, 0, output.Length);
        Require(Math.Abs(output[^1] - 0.4f) < 0.001f, "Music did not finish fading out.");

        gate.SetBlocked(true);
        music.SetDictating(true);
        clock.Now = 9_999;
        music.Read(output, 0, output.Length);
        Require(trackStarts == 1 && output.All(value => value == 0), "A new dictation reused the previous start time.");

        var noFade = new DictationMusic(gate.ToSampleProvider(), () => new ConstantSamples(format),
            clock, fadeSeconds: 0, musicGain: 0.5);
        noFade.SetDictating(true);
        clock.Now += 5_000;
        noFade.Read(output, 0, output.Length);
        Require(output.All(value => value == 0.5f), "Music did not start at the configured gain with fade off.");
        noFade.SetDictating(false);
        noFade.Read(output, 0, output.Length);
        Require(output.All(value => value == 0f), "Music did not stop immediately with fade off.");
    }

    private sealed class TestClock : TimeProvider
    {
        public long Now { get; set; }
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => Now;
    }

    private sealed class ConstantSamples(WaveFormat format) : ISampleProvider
    {
        public WaveFormat WaveFormat => format;
        public int Read(float[] buffer, int offset, int count)
        {
            Array.Fill(buffer, 1f, offset, count);
            return count;
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
