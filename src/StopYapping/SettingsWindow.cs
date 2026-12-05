using System.Diagnostics;
using System.Runtime.InteropServices;

namespace StopYapping;

internal sealed class SettingsWindow : Form
{
    private readonly ComboBox microphones = new() { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Fill };
    private readonly NumericUpDown milliseconds = new() { Minimum = 60, Maximum = 500, Increment = 10, Width = 100 };
    private readonly Label routeStatus = Caption("");
    private readonly CheckBox discordMuteEnabled = new() { Text = "Mute in Discord while dictating", AutoSize = true };
    private readonly CheckBox musicEnabled = new()
    {
        Text = $"Play music after {DictationMusic.StartDelaySeconds} seconds of dictation",
        AutoSize = true
    };
    private readonly Label musicFile = Caption("");
    private readonly Label detectionStatus = Caption("");
    private readonly Button detectionButton = new() { AutoSize = true };
    private MeetingDetectionInput? detectionInput;

    public SettingsWindow(AudioEndpoint[] inputs, AudioEndpoint? selected, Preferences preferences, bool cableInstalled)
    {
        Text = "Stop Yapping settings";
        AutoScaleDimensions = new SizeF(96F, 96F);
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        StartPosition = FormStartPosition.CenterScreen;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MinimizeBox = false;
        MaximizeBox = false;
        MinimumSize = new Size(480, 0);

        var fields = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Padding = new Padding(20),
            ColumnCount = 1
        };
        fields.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        fields.Controls.Add(routeStatus);
        fields.Controls.Add(Caption("Microphone for calls"));
        microphones.Items.AddRange(inputs);
        microphones.SelectedItem = selected;
        fields.Controls.Add(microphones);
        fields.Controls.Add(Caption("First-word protection (ms)"));
        milliseconds.Value = preferences.DelayMs;
        fields.Controls.Add(milliseconds);
        fields.Controls.Add(Caption("Increase this if the start of your dictation slips through."));
        fields.Controls.Add(Caption(cableInstalled
            ? "Choose CABLE Output as the microphone in the call apps you want to mute."
            : "Install VB-CABLE, then choose CABLE Output in your call apps."));
        if (!cableInstalled)
        {
            var link = new LinkLabel { Text = "Get VB-CABLE from the official website", AutoSize = true };
            link.LinkClicked += (_, _) => Process.Start(new ProcessStartInfo("https://vb-audio.com/Cable/") { UseShellExecute = true });
            fields.Controls.Add(link);
        }

        discordMuteEnabled.Checked = preferences.DiscordMuteEnabled;
        fields.Controls.Add(discordMuteEnabled);
        MusicPath = preferences.MusicPath;
        musicEnabled.Checked = preferences.MusicEnabled;
        fields.Controls.Add(musicEnabled);
        musicFile.Text = Path.GetFileName(MusicPath) ?? "No audio file selected";
        fields.Controls.Add(musicFile);
        var chooseMusic = new Button { Text = "Choose audio file…", AutoSize = true };
        fields.Controls.Add(chooseMusic);

        fields.Controls.Add(Caption("Vowen meeting detection"));
        fields.Controls.Add(detectionStatus);
        fields.Controls.Add(detectionButton);
        detectionButton.Click += (_, _) => RefreshMeetingDetection(detectionInput switch
        {
            MeetingDetectionInput.WindowsDefault => true,
            MeetingDetectionInput.Cable => false,
            _ => null
        });
        Shown += (_, _) => RefreshMeetingDetection();

        var buttons = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.RightToLeft,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = false,
            Margin = new Padding(0, 10, 0, 0)
        };
        var save = new Button { Text = "Save", DialogResult = DialogResult.OK, AutoSize = true };
        var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, AutoSize = true };
        void UpdateSave() => save.Enabled = Microphone is not null && (!MusicEnabled || MusicPath is not null);
        microphones.SelectedIndexChanged += (_, _) => UpdateSave();
        musicEnabled.CheckedChanged += (_, _) => UpdateSave();
        chooseMusic.Click += (_, _) =>
        {
            ChooseMusic();
            UpdateSave();
        };
        UpdateSave();
        buttons.Controls.Add(save);
        buttons.Controls.Add(cancel);
        fields.Controls.Add(buttons);
        AcceptButton = save;
        CancelButton = cancel;
        Controls.Add(fields);
    }

    public AudioEndpoint? Microphone => microphones.SelectedItem as AudioEndpoint;
    public int DelayMs => (int)milliseconds.Value;
    public bool MusicEnabled => musicEnabled.Checked;
    public bool DiscordMuteEnabled => discordMuteEnabled.Checked;
    public string? MusicPath { get; private set; }

    private void ChooseMusic()
    {
        using var picker = new OpenFileDialog
        {
            Title = "Choose music for dictation",
            Filter = "Audio files (*.mp3;*.wav;*.m4a)|*.mp3;*.wav;*.m4a",
            CheckFileExists = true
        };
        if (picker.ShowDialog(this) != DialogResult.OK)
            return;

        try
        {
            using var file = new LoopingMusicFile(picker.FileName);
            MusicPath = picker.FileName;
            musicFile.Text = Path.GetFileName(MusicPath);
            musicEnabled.Checked = true;
        }
        catch (Exception error)
        {
            Trace.WriteLine(error.Message, "Stop Yapping");
            MessageBox.Show(this, "Could not open this audio file. Choose an MP3, WAV or M4A file.",
                Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    internal void UpdateRouteStatus(string? value)
    {
        routeStatus.Text = value;
        routeStatus.Visible = !string.IsNullOrEmpty(value);
    }

    private void RefreshMeetingDetection(bool? useCable = null)
    {
        detectionInput = null;
        detectionButton.Text = "Check again";
        try
        {
            detectionInput = useCable is bool enabled ? VowenMeetingDetection.UseCable(enabled) : VowenMeetingDetection.Read();
            (detectionButton.Text, detectionStatus.Text) = detectionInput switch
            {
                MeetingDetectionInput.WindowsDefault => ("Use CABLE Output", "Vowen checks your Windows default microphone. Use the cable to detect calls that use CABLE Output."),
                MeetingDetectionInput.Cable => ("Restore Windows default", "Vowen is configured to detect calls that use CABLE Output."),
                _ => ("Check again", "Vowen's detector already has a custom Windows input.")
            };
            if (useCable.HasValue)
                detectionStatus.Text += " Restart Vowen to apply.";
        }
        catch (InvalidOperationException error)
        {
            detectionStatus.Text = error.Message;
        }
        catch (Exception error) when (error is COMException or DllNotFoundException or EntryPointNotFoundException or UnauthorizedAccessException)
        {
            Trace.WriteLine(error.Message, "Stop Yapping");
            detectionStatus.Text = "Windows could not read or change Vowen's detection input.";
        }
    }

    private static Label Caption(string value) => new()
    {
        Text = value,
        AutoSize = true,
        MaximumSize = new Size(420, 0),
        Margin = new Padding(3, 8, 3, 4)
    };
}
