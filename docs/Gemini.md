The root cause is a logic deadlock in your while (_running) loop, compounded by a thread-affinity mismatch with your WPF HWND.
1. Why OnRecvOpen Never Fires (The Deadlock)
Look at your message pump loop:
C#
while (_running)
{
    if (!_connected)
    {
        AttemptConnection();       // creates a new SimConnect instance
        _connectionAttempts++;
        Thread.Sleep(1000);
        continue;                  // <-- SKIPS ReceiveMessage()!
    }

    _simConnect?.ReceiveMessage(); // <-- NEVER REACHED until _connected == true
    Thread.Sleep(16);
}
_connected starts as false.
AttemptConnection() calls new SimConnect(...) (which actually succeeds and queues the SIMCONNECT_RECV_OPEN packet in SimConnect's buffer).
You immediately hit continue;, never calling _simConnect.ReceiveMessage().
OnRecvOpen is only dispatched inside ReceiveMessage(), so _connected never becomes true.
One second later, AttemptConnection() overwrites _simConnect with a brand-new SimConnect instance (leaking the previous one without calling Dispose()), resetting the handshake before ReceiveMessage() is ever called.
2. Why PeekMessage / WM_USER_SIMCONNECT Didn't Help Either
Windows message queues are thread-affine:
_windowHandle was created on the WPF UI thread, so SimConnect posts WM_USER_SIMCONNECT (0x0402) to the UI thread's message queue—not your background SimConnect thread's queue.
Calling PeekMessage on the background thread sees nothing, and WPF's UI thread ignores 0x0402 unless you attach an HwndSource.AddHook on the UI thread.
For a dedicated background SimConnect thread, you don't need an HWND at all—use an AutoResetEvent (WaitHandle) instead.
3. Recommended Fix (Dedicated Thread + EventWaitHandle)
Pass IntPtr.Zero for hWnd and an AutoResetEvent for hEventHandle. SimConnect will signal the event whenever a message (including SIMCONNECT_RECV_OPEN) is ready to be read by ReceiveMessage():
C#
private SimConnect? _simConnect;
private readonly AutoResetEvent _simConnectEvent = new(false);
private volatile bool _connected;
private volatile bool _running;

private void RunSimConnectLoop()
{
    int attempts = 0;

    while (_running)
    {
        if (_simConnect == null)
        {
            if (!TryConnect(ref attempts))
            {
                Thread.Sleep(1000);
                continue;
            }
        }

        // Wait up to 1000ms for SimConnect to signal incoming data (including SIMCONNECT_RECV_OPEN)
        if (_simConnectEvent.WaitOne(1000))
        {
            try
            {
                _simConnect?.ReceiveMessage();
            }
            catch (COMException ex)
            {
                _logger.LogWarning("SimConnect disconnected: {Message}", ex.Message);
                CleanupConnection();
            }
        }
        else if (!_connected)
        {
            // Still no OnRecvOpen after 1s; clean up before retrying
            _logger.LogWarning("Handshake timed out waiting for OnRecvOpen.");
            CleanupConnection();
        }
    }

    CleanupConnection();
}

private bool TryConnect(ref int attempts)
{
    try
    {
        attempts++;
        _connected = false;
        _simConnectEvent.Reset();

        // No HWND needed when using an EventWaitHandle on a background thread
        _simConnect = new SimConnect(
            "TrafficBrain",
            IntPtr.Zero,
            0,
            _simConnectEvent,
            0
        );

        _simConnect.OnRecvOpen += OnRecvOpen;
        _simConnect.OnRecvQuit += OnRecvQuit;
        _simConnect.OnRecvException += OnRecvException;
        _simConnect.OnRecvSimobjectData += OnRecvSimobjectData;

        _logger.LogInformation("SimConnect connection attempt #{Attempt} opened; waiting for OnRecvOpen...", attempts);
        return true;
    }
    catch (COMException ex)
    {
        _logger.LogDebug("SimConnect not available (attempt #{Attempt}): {Message}", attempts, ex.Message);
        CleanupConnection();
        return false;
    }
}

private void CleanupConnection()
{
    _connected = false;
    if (_simConnect != null)
    {
        _simConnect.Dispose();
        _simConnect = null;
    }
}
(If you ever stop the thread from outside, also signal _simConnectEvent.Set() after setting _running = false so WaitOne wakes up immediately.)
Answers to Your Specific Questions
Is the SimConnect constructor signature correct for MSFS 2024?
Yes—(string szName, IntPtr hWnd, uint UserEventWin32, WaitHandle hEventHandle, uint ConfigIndex) is unchanged from FSX / MSFS 2020.
Does MSFS 2024 require SimConnect.cfg?
No. With ConfigIndex = 0 and no SimConnect.cfg, it connects locally automatically. (SimConnect.cfg is only needed for remote connections or custom protocols—make sure you don't have a stale SimConnect.cfg in Documents or next to your .exe redirecting traffic elsewhere.)
Is there a different pipe name or connection pattern for MSFS 2024?
No. The MSFS 2024 SDK's SimConnect.dll handles transport discovery internally when ConfigIndex = 0.
Should WM_USER_SIMCONNECT arrive at the HWND, or does ReceiveMessage() handle everything?
WM_USER_SIMCONNECT is strictly a wake-up signal telling your WndProc when to call ReceiveMessage(). ReceiveMessage() is what actually reads from the pipe and fires OnRecvOpen and other callbacks. Using EventWaitHandle replaces the HWND wake-up signal cleanly on a background thread.
How to verify the SimConnect server is running in MSFS 2024?
The fact that new SimConnect(...) did not throw a COMException already confirms MSFS 2024's SimConnect server accepted the connection. For deeper diagnostics, you can enable DevMode → Tools → SimConnect Inspector/Console inside MSFS 2024, or place a SimConnect.ini with level=verbose and console=1 in the MSFS 2024 LocalState folder (MS Store) or %APPDATA%\Microsoft Flight Simulator 2024\ (Steam).
Does the managed DLL version matter?
Yes—keep Microsoft.FlightSimulator.SimConnect.dll paired with the matching x64 native SimConnect.dll from the MSFS 2024 SDK copied alongside your .exe, and ensure your project targets x64 (not AnyCPU with Prefer 32-bit). Because new SimConnect(...) returned without DllNotFoundException, BadImageFormatException, or COMException, your DLL pairing is already working.
