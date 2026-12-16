# HELP REQUEST - WPF UI not updating when SimConnect connects

## Context
Building a C# WPF app for MSFS 2024 traffic injection. Using SimConnect library with dedicated thread + message pump pattern.

## Problem
SimConnect IS connecting successfully (confirmed in logs), but the WPF UI is NOT updating to reflect the connection status.

**Log shows:**
```
2026-12-14 20:01:55.078 [INF] ✓ Connected to SunRise v12.2.282174
```

**UI still shows:**
```
⏳ Waiting for SimConnect...
[Start button disabled]
```

## Current Architecture

### SimConnect Thread (SimConnectClient.cs)
- Dedicated thread running message pump
- Fires `Connected` event when `OnRecvOpen` received
- Event defined as: `public event EventHandler? Connected;`

### UI Thread (Program.cs)
```csharp
_simConnect.Connected += (s, e) =>
{
    window.Dispatcher.Invoke(() =>
    {
        startButton.IsEnabled = true;
        statusText.Text = statusText.Text.Replace("⏳ Waiting for SimConnect...", 
            "✅ SimConnect connected!");
    });
};
```

## What We Know
1. SimConnect thread starts successfully
2. Connection happens (log confirms it)
3. `Connected` event subscription happens AFTER `_simConnect.Start()` but BEFORE `app.Run(window)`
4. `window` is definitely created before the event handler is subscribed
5. No exceptions in logs
6. The event handler with detailed logging is NOT executing (new log messages don't appear)

## Timing Issue?
The event might be firing BEFORE the UI subscribes to it because:
- `_simConnect.Start()` is called early
- Connection happens quickly
- Event subscription happens later when building UI

## Question
How do I either:
A) Ensure the UI event handler executes even if connection happens before subscription, OR
B) Poll `_simConnect.IsConnected` from UI thread to update when ready, OR
C) Use a different synchronization pattern that guarantees UI update?

## Constraints
- Cannot modify SimConnect thread pattern (required for MSFS SDK)
- Must use WPF Dispatcher for UI updates
- SimConnect is external library (Microsoft.FlightSimulator.SimConnect)

What's the most reliable way to update WPF UI when SimConnect connects, given potential timing issues?
