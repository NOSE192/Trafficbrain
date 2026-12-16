The log and code you posted point to a likely cause, but I'm going to verify a few SDK details before answering.

This looks like a bug in your pump loop rather than anything MSFS 2024 is doing.

As pasted, ReceiveMessage() is only reachable once _connected is true. But _connected is only set inside OnRecvOpen, and the managed wrapper only raises its OnRecv… events as a result of you calling ReceiveMessage(). While disconnected you hit continue every second and never pump the queue, so nothing can ever set _connected. That also explains the silent OnRecvException. Your notes say ReceiveMessage() returns immediately, but in the posted loop it's never called in that state, so tell me if your real code differs.
docs.flightsimulator.com
devsupport.flightsimulator.com

The same branch also builds a new SimConnect every second without disposing the old one. That leaves orphaned connections nobody reads from, each with its own OPEN message waiting.

Create the connection once, pump always, and tear it down only if OPEN doesn't arrive in time:

csharp
while (_running)
{
    try
    {
        _sim ??= OpenSim();                  // your constructor + the += lines, called ONCE
        _sim.ReceiveMessage();               // pump even before _connected is true

        if (!_connected && DateTime.UtcNow > _openDeadline)
            throw new TimeoutException("No OPEN from sim");
    }
    catch (Exception ex)                     // COMException if the sim exits, timeout, ...
    {
        _logger.LogWarning("SimConnect reset: {Msg}", ex.Message);
        CloseSim();                          // _connected = false; Dispose(); _sim = null;
        Thread.Sleep(2000);
        continue;
    }
    Thread.Sleep(10);                        // shorten (or wait on an event handle) for high-rate data
}

OpenSim() should set _openDeadline to now + ~10 s. Leave your constructor arguments as they are for this first test.

The timeout matters because a successful constructor only proves the transport connected. One forum reply notes that Open can report success yet never actually complete the connection if you try at a bad moment. Handlers run inside ReceiveMessage(), so an exception thrown from one (say, your data definitions in OnRecvOpen) will land in that catch too, and the log line will show it.
devsupport.flightsimulator.com

On your questions:

Constructor signature. It hasn't changed. The FSX-era sample and the current MSFS 2024 docs make the same call as yours. One correction: the 4th argument isn't a pipe selector, despite your // local pipe comment. It's an optional WaitHandle that SimConnect signals when messages are waiting, so null is fine.
Sample: System Event.cs
 +3
SimConnect.cfg. You don't need one. The client-side cfg is only for reaching a sim on a remote machine, and the sim starts local Pipe, IPv4 and IPv6 servers by default, so SimConnect.xml isn't required either. A stray cfg can do harm, though. One developer found a SimConnect.cfg in Documents was breaking other clients, so delete any you have while testing.
docs.flightsimulator.com
 +2
Different pattern for 2024? No, it's the same open, handlers, pump flow. The notable change is that dynamic ports are deprecated and local connections should favor pipes, which is already the default.
docs.flightsimulator.com
WM_USER_SIMCONNECT. With an HWND, SimConnect posts your 0x0402 message as a wake-up call. It carries no data, and you still have to ask SimConnect for the message. ReceiveMessage() doesn't read the window queue, so you must call it yourself, either from a WndProc/HwndSource hook on the UI thread or by polling from your own thread. Your PeekMessage attempt couldn't work because that HWND belongs to the WPF UI thread, so a loop on the SimConnect thread never sees its messages. Since you're polling, the HWND is optional. Also, SimConnect clients aren't thread-safe, so keep every SimConnect call on that one thread.
devsupport.flightsimulator.com
docs.flightsimulator.com
Verifying the server. Check that the pipes exist with [IO.Directory]::GetFiles("\\.\pipe\") | Select-String SimConnect. One MSFS 2024 user reported pipes named Custom\SimConnect and Microsoft Flight Simulator\SimConnect on a working setup. In Developer Mode, Tools → SimConnect Inspector lets you select a connection and inspect statistics, exceptions and data definitions. As a control test, run the SDK's SimVarWatcher sample against the same session. An SDK developer suggested exactly that, and in one reported case every client, even the SDK samples, failed until MSFS was fully restarted.
SimConnect_Open consistently returns E_FAIL in MSFS 2024 1.7.35.0
 +2
DLL versions. Use the managed DLL and native SimConnect.dll from the same 2024 SDK, both next to your exe, x64. Your paste lists the native one at C:\MSFS 2024 SDK\lib\SimConnect.dll, but the SDK normally keeps it under SimConnect SDK\lib, so confirm which copy actually loads (Process Explorer, or Process.GetCurrentProcess().Modules). Skip SimConnect.msi: an SDK developer said it may install obsolete DLLs and to use the SDK's own include and lib files. A mismatch usually fails loudly at construction, though, so I wouldn't start there.
devsupport.flightsimulator.com

If OPEN still doesn't arrive after the loop fix, log when ReceiveMessage() first runs, whether it throws, and anything from OnRecvException. That will narrow it down quickly.