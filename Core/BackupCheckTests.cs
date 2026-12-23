// SPDX-License-Identifier: GPL-2.0-or-later
// © itsnateai

using System.Diagnostics;
using System.Reflection;
using EQSwitch.Config;
using EQSwitch.Models;

namespace EQSwitch.Core;

/// <summary>
/// Tests for the v3.25.0 recovery paths run by TrayManager's backup timer.
/// Invoked via --test-backup-checks. Returns 0 on success, 1 on any failure.
/// Uses real Win32 calls where the behaviour under test belongs to Windows.
/// </summary>
public static class BackupCheckTests
{
    private static int _failures;

    public static int RunAll()
    {
        _failures = 0;
        BusyWindowDoesNotBlockTitleChange();
        RefusedTitleIsRetried();
        HeldHotkeyIsPickedUpWhenFree();
        UnregisterAllForgetsHeldHotkeys();
        HookRefreshFollowsInstallState();
        Console.WriteLine(_failures == 0 ? "BackupCheckTests: ALL PASS" : $"BackupCheckTests: {_failures} FAILED");
        return _failures == 0 ? 0 : 1;
    }

    private static void Check(string name, bool ok)
    {
        Console.WriteLine($"  {(ok ? "PASS" : "FAIL")}  {name}");
        if (!ok) _failures++;
    }

    // The bug: SetWindowText waited for a window whose thread was busy, for as long as it was busy.
    private static void BusyWindowDoesNotBlockTitleChange()
    {
        using var ready = new ManualResetEventSlim();
        IntPtr hwnd = IntPtr.Zero;
        var owner = new Thread(() =>
        {
            using var form = new Form { ShowInTaskbar = false };
            hwnd = form.Handle; // created, never shown
            ready.Set();
            Thread.Sleep(2000); // busy. Not an event wait: on an STA thread those still answer messages.
        });
        owner.SetApartmentState(ApartmentState.STA);
        owner.Start();
        ready.Wait();

        var sw = Stopwatch.StartNew();
        bool ok = new WindowsApi().SetWindowText(hwnd, "x");
        sw.Stop();
        owner.Join();

        Check($"busy window: gives up quickly ({sw.ElapsedMilliseconds} ms)", sw.ElapsedMilliseconds < 1000);
        Check("busy window: reports failure", !ok);

        using var live = new Form { ShowInTaskbar = false };
        Check("live window: reports success", new WindowsApi().SetWindowText(live.Handle, "ö¿ title ¿ö"));
        Check("live window: title set, accents intact", live.Text == "ö¿ title ¿ö");
    }

    private static void RefusedTitleIsRetried()
    {
        var api = DispatchProxy.Create<IWindowsApi, FakeApi>();
        var fake = (FakeApi)(object)api;
        var config = new AppConfig();
        config.Layout.WindowTitleTemplate = "{CHAR} {SLOT}";
        var wm = new WindowManager(config, api);
        var client = new EQClient(1234, new IntPtr(1), 0) { BoundCharacterName = "Bob" };
        var clients = new[] { client };

        fake.AcceptTitle = false;
        wm.SetWindowTitle(client, 2);
        Check("refused title: not recorded as set", client.WindowTitle == "" && client.PendingTitleSlot == 2);

        fake.AcceptTitle = true;
        wm.RetryPendingTitles(clients, _ => true);
        Check("refused title: left alone during a login", client.PendingTitleSlot == 2);

        wm.RetryPendingTitles(clients, _ => false);
        Check("refused title: applied on retry with its slot", client.WindowTitle == "Bob 3" && client.PendingTitleSlot == null);

        int calls = fake.TitleCalls;
        wm.RetryPendingTitles(clients, _ => false);
        Check("nothing waiting: no further calls", fake.TitleCalls == calls);
    }

    private const string TestCombo = "Ctrl+Alt+Shift+F24";

    private static void HeldHotkeyIsPickedUpWhenFree()
    {
        using var other = new HotkeyManager();
        using var ours = new HotkeyManager();
        Check("held hotkey: other app registers it", other.Register(TestCombo, () => { }) > 0);
        Check("held hotkey: our register fails", ours.Register(TestCombo, () => { }) == -1);
        Check("held hotkey: still held, nothing recovered", ours.RetryPending().Count == 0);
        other.UnregisterAll();
        Check("held hotkey: picked up once free", ours.RetryPending().SequenceEqual(new[] { TestCombo }));
        Check("held hotkey: we now own it", other.Register(TestCombo, () => { }) == -1);
        Check("held hotkey: not retried again", ours.RetryPending().Count == 0);
    }

    // Settings suspends hotkeys with UnregisterAll; a retry must not bring one back meanwhile.
    private static void UnregisterAllForgetsHeldHotkeys()
    {
        using var other = new HotkeyManager();
        using var ours = new HotkeyManager();
        other.Register(TestCombo, () => { });
        ours.Register(TestCombo, () => { });
        ours.UnregisterAll();
        other.UnregisterAll();
        Check("suspended hotkeys: retry brings nothing back", ours.RetryPending().Count == 0);
    }

    private static void HookRefreshFollowsInstallState()
    {
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());
        try
        {
            using var hook = new KeyboardHookManager();
            Check("hook: refresh does nothing before install", !hook.Refresh());
            Check("hook: installs", hook.Install());
            Check("hook: refresh replaces it", hook.Refresh() && hook.Refresh());
            hook.Reset();
            Check("hook: refresh does not undo a reset", !hook.Refresh());
        }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }
    }

    public class FakeApi : DispatchProxy
    {
        public bool AcceptTitle;
        public int TitleCalls;

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            switch (method!.Name)
            {
                case nameof(IWindowsApi.IsWindow): return true;
                case nameof(IWindowsApi.SetWindowText): TitleCalls++; return AcceptTitle;
                default: throw new NotSupportedException(method.Name);
            }
        }
    }
}
