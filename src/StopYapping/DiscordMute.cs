using Accessibility;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace StopYapping;

internal sealed class DiscordMute
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(200);
    private volatile bool requested;
    private volatile bool unavailable;
    private bool handled;
    private bool confirmed;
    private long invokedAt;
    private DiscordControl? owned;

    public bool Unavailable => unavailable;

    public void SetRequested(bool value) => requested = value;

    public async Task RunAsync(CancellationToken stop)
    {
        try
        {
            while (!stop.IsCancellationRequested)
            {
                Update(requested);
                await Task.Delay(PollInterval, stop).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        finally
        {
            // Give Discord time to report a click already queued when the app exits.
            for (int attempt = 0; owned is not null && attempt < 5; attempt++)
            {
                Update(false);
                if (owned is not null)
                    await Task.Delay(PollInterval).ConfigureAwait(false);
            }
        }
    }

    private void Update(bool mute)
    {
        try
        {
            if (!mute)
            {
                unavailable = false;
                handled = false;
            }

            if (owned is DiscordControl current)
            {
                if (!current.Window.IsValid)
                {
                    owned = null;
                    handled = false;
                }
                else if (current.Button.IsMuted)
                {
                    confirmed = true;
                    if (!mute)
                    {
                        current.Button.Invoke();
                        owned = null;
                    }
                }
                else if (confirmed || Environment.TickCount64 - invokedAt >= 1000)
                {
                    // A manual unmute takes precedence over this session.
                    unavailable = mute && !confirmed;
                    owned = null;
                }
                return;
            }

            if (!mute || handled)
                return;

            DiscordControl? control = FindControl();
            unavailable = control is null;
            if (control is not DiscordControl found)
                return;
            if (!found.Button.IsMuted)
            {
                found.Button.Invoke();
                invokedAt = Environment.TickCount64;
                confirmed = false;
                owned = found;
            }
            handled = true;
        }
        catch (Exception error) when (error is COMException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            unavailable = mute;
            if (owned is DiscordControl previous)
            {
                // Discord can replace the accessibility tree when switching channels.
                DiscordControl? replacement = TryFindControl();
                if (replacement is DiscordControl next && next.Window == previous.Window)
                    owned = next;
            }
        }
    }

    private static DiscordControl? TryFindControl()
    {
        try { return FindControl(); }
        catch (Exception error) when (error is COMException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    private static DiscordControl? FindControl()
    {
        Process[] processes = Process.GetProcessesByName("Discord");
        try
        {
            foreach (Process process in processes)
            {
                nint handle = process.MainWindowHandle;
                if (handle == 0)
                    continue;

                var window = new DiscordWindow(handle, (uint)process.Id);
                if (!window.IsValid)
                    continue;
                Guid iid = typeof(IAccessible).GUID;
                if (AccessibleObjectFromWindow(handle, ObjIdClient, ref iid, out IAccessible root) < 0)
                    continue;
                int remaining = 4000;
                if (FindInputButton(new Element(root), ref remaining, 0) is Element button)
                    return new DiscordControl(window, button);
            }
        }
        finally
        {
            foreach (Process process in processes)
                process.Dispose();
        }
        return null;
    }

    private static Element? FindInputButton(Element root, ref int remaining, int depth)
    {
        if (--remaining < 0 || depth > 80)
            return null;

        Element[] children = root.Children();
        for (int i = 1; i < children.Length; i++)
        {
            // The input options are adjacent to the microphone toggle. The headset has its own output options.
            if (children[i].Role == RolePushButton &&
                children[i].Name is "Opzioni di ingresso" or "Input Options" or "Input options" &&
                children[i - 1].Role == RoleCheckButton)
                return children[i - 1];
        }
        foreach (Element child in children)
        {
            if (FindInputButton(child, ref remaining, depth + 1) is Element button)
                return button;
            if (remaining < 0)
                break;
        }
        return null;
    }

    private readonly record struct DiscordControl(DiscordWindow Window, Element Button);

    private readonly record struct DiscordWindow(nint Handle, uint ProcessId)
    {
        public bool IsValid =>
            GetWindowThreadProcessId(Handle, out uint pid) != 0 && pid == ProcessId;
    }

    private readonly record struct Element(IAccessible Accessible, int Id = 0)
    {
        public int Role => Accessible.get_accRole(Id) is int role ? role : 0;
        public string? Name => Accessible.get_accName(Id);
        public bool IsMuted => Accessible.get_accState(Id) is int state
            ? (state & (StatePressed | StateChecked)) != 0
            : throw new InvalidOperationException("Discord did not expose a mute state.");

        public void Invoke() => Accessible.accDoDefaultAction(Id);

        public Element[] Children()
        {
            if (Id != 0 || Accessible.accChildCount <= 0)
                return [];
            var raw = new object[Math.Min(4000, Accessible.accChildCount)];
            if (AccessibleChildren(Accessible, 0, raw.Length, raw, out int actual) < 0)
                return [];
            var children = new List<Element>(actual);
            for (int i = 0; i < actual; i++)
            {
                if (raw[i] is IAccessible nested)
                    children.Add(new Element(nested));
                else if (raw[i] is int childId)
                    children.Add(new Element(Accessible, childId));
            }
            return children.ToArray();
        }
    }

    private const uint ObjIdClient = 0xFFFFFFFC;
    private const int RolePushButton = 43;
    private const int RoleCheckButton = 44;
    private const int StatePressed = 0x8;
    private const int StateChecked = 0x10;

    [DllImport("oleacc.dll", ExactSpelling = true)]
    private static extern int AccessibleObjectFromWindow(nint hwnd, uint objectId, ref Guid iid,
        [MarshalAs(UnmanagedType.Interface)] out IAccessible accessible);

    [DllImport("oleacc.dll", ExactSpelling = true)]
    private static extern int AccessibleChildren(IAccessible container, int start, int count,
        [Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 2)] object[] children, out int actual);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern uint GetWindowThreadProcessId(nint hwnd, out uint processId);
}
