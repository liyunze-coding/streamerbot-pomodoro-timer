// Author: rythondev , https://twitch.tv/rythondev , https://x.com/rythondev, https://ko-fi.com/rython
// Contact: rythondev@gmail.com , or on the above mentioned social media.
//
// This code is licensed under the GNU General Public License Version 3 (GPLv3).
//
// For more details, see https://www.gnu.org/licenses/gpl-3.0.en.html.
using System;
using System.Collections.Generic;
using Newtonsoft.Json;

#region Configuration
public class PomodoroConfig
{
    // Default values, can be overridden by action arguments (see CPHInline.LoadConfig)
    public int WorkMinutes = 50;
    public int BreakMinutes = 10;
    public int LongBreakMinutes = 15;
    public int LongBreakEvery = 3; // every Nth pomodoro the break is a long break
    public int TotalPomodoros = 5; // pomodoros (work sessions) per full run
    public bool NoLastBreak = true; // true = finish right after the last work session, no final break

    // SOUNDS
    public bool BrowserSourceSound = true; // true = sound on browser source | false = sound on streamer.bot

    public string WorkSoundFilePath = "";
    public string BreakSoundFilePath = "";
    public string LongBreakSoundFilePath = "";
    public string EndSoundFilePath = "";

    // Pre-work-end ad break (fires once per work phase when remaining time crosses the threshold)
    public bool EnablePreWorkEndAds = true;
    public int AdDurationSeconds = 180; // 30, 60, 90, 120, 150, or 180

    // Pre-break-end warning (fires once per break / long break phase)
    public int PreBreakEndWarningSeconds = 30;
}

#endregion
#region Data Models
public enum PomodoroPhase
{
    Work,
    Break,
    LongBreak,
    Finished
}

public class PomodoroResponse
{
    public bool Success;
    public string Message;
    public PomodoroResponse(bool success, string message)
    {
        this.Success = success;
        this.Message = message;
    }
}

#endregion
#region Pomodoro Engine
public class PomodoroEngine
{
    private readonly object stateLock = new object();
    private readonly Action<string, object> broadcast; // (eventName, stateSnapshot)
    private readonly Action<object> persistTimerStatus;
    private readonly Action onWorkStart;
    private readonly Action onBreakStart;
    private readonly Action onLongBreakStart;
    private readonly Action onTimerEnd;
    private readonly Action<int> onPreWorkEnd;
    private readonly Action onPreBreakEnd;
    private bool preWorkEndWarningFired;
    private bool preBreakEndWarningFired;
    private System.Timers.Timer statusTickTimer;
    private PomodoroConfig config = new PomodoroConfig();
    private PomodoroPhase phase = PomodoroPhase.Work;
    private int currentPomodoro = 0; // 1-based once running
    private bool paused = false;
    private bool flow = false;
    private DateTime phaseEndsAt = DateTime.MinValue;
    private DateTime phaseStartedAtUtc = DateTime.MinValue;
    private double remainingMsAtPause = 0;
    private double currentPhaseDurationMs = 0;
    public PomodoroEngine(
        Action<string, object> broadcast,
        Action<object> persistTimerStatus,
        Action onWorkStart,
        Action onBreakStart,
        Action onLongBreakStart,
        Action onTimerEnd,
        Action<int> onPreWorkEnd,
        Action onPreBreakEnd)
    {
        this.broadcast = broadcast;
        this.persistTimerStatus = persistTimerStatus;
        this.onWorkStart = onWorkStart;
        this.onBreakStart = onBreakStart;
        this.onLongBreakStart = onLongBreakStart;
        this.onTimerEnd = onTimerEnd;
        this.onPreWorkEnd = onPreWorkEnd;
        this.onPreBreakEnd = onPreBreakEnd;
        ResetToReady();
    }

#region Public Commands
    public PomodoroResponse Start(PomodoroConfig newConfig)
    {
        lock (stateLock)
        {
            if (IsActive())
                return new PomodoroResponse(false, "❌ A pomodoro session is already running! Use !timer pause, !timer skip, or wait for it to finish.");
            config = newConfig;
            currentPomodoro = 1;
            paused = false;
            flow = false;
            EnterPhase(PomodoroPhase.Work);
            broadcast("start", GetSnapshot());
            RaisePendingPhaseEvent();
            return new PomodoroResponse(true, $"🍅 Pomodoro started! Work session 1/{config.TotalPomodoros} ({config.WorkMinutes} min). Let's get it!");
        }
    }

    public PomodoroResponse Pause()
    {
        lock (stateLock)
        {
            if (!IsActive())
                return new PomodoroResponse(false, "❌ No pomodoro session is running.");
            if (paused)
                return new PomodoroResponse(false, "❌ The timer is already paused.");
            paused = true;
            remainingMsAtPause = Math.Max(0, (phaseEndsAt - DateTime.UtcNow).TotalMilliseconds);
            phaseEndsAt = DateTime.MinValue;
            EnsureStatusTick();
            broadcast("pause", GetSnapshot());
            return new PomodoroResponse(true, $"⏸️ Timer paused with {FormatRemaining(remainingMsAtPause)} left in {PhaseLabel(phase)}.");
        }
    }

    public PomodoroResponse Resume()
    {
        lock (stateLock)
        {
            if (!IsActive())
                return new PomodoroResponse(false, "❌ No pomodoro session is running.");
            if (!paused)
                return new PomodoroResponse(false, "❌ The timer is not paused.");
            paused = false;
            flow = false;
            ScheduleTimer(remainingMsAtPause);
            broadcast("resume", GetSnapshot());
            return new PomodoroResponse(true, $"▶️ Timer resumed! {FormatRemaining(remainingMsAtPause)} left in {PhaseLabel(phase)}.");
        }
    }

    // Flow pauses the session and shows the flow label until !timer pomo.
    public PomodoroResponse Flow()
    {
        lock (stateLock)
        {
            if (flow)
                return new PomodoroResponse(false, "❌ Already in flow mode. Use !timer pomo to continue the pomodoro.");
            if (!IsActive())
            {
                flow = true;
                broadcast("flow", GetSnapshot());
                return new PomodoroResponse(true, "🌊 Flow mode on! Use !timer pomo to leave flow mode.");
            }
            if (!paused)
            {
                paused = true;
                remainingMsAtPause = Math.Max(0, (phaseEndsAt - DateTime.UtcNow).TotalMilliseconds);
                phaseEndsAt = DateTime.MinValue;
                EnsureStatusTick();
            }
            flow = true;
            broadcast("flow", GetSnapshot());
            return new PomodoroResponse(true, $"🌊 Flow mode on! Pomodoro paused with {FormatRemaining(remainingMsAtPause)} left in {PhaseLabel(phase)}. Use !timer pomo to continue.");
        }
    }

    public PomodoroResponse Pomo()
    {
        lock (stateLock)
        {
            if (!flow)
                return new PomodoroResponse(false, "❌ Not in flow mode.");
            flow = false;
            if (!IsActive())
            {
                broadcast("pomo", GetSnapshot());
                return new PomodoroResponse(true, "🍅 Flow mode off.");
            }
            paused = false;
            ScheduleTimer(remainingMsAtPause);
            broadcast("pomo", GetSnapshot());
            return new PomodoroResponse(true, $"🍅 Back to the pomodoro! {FormatRemaining(remainingMsAtPause)} left in {PhaseLabel(phase)}.");
        }
    }

    public PomodoroResponse Skip()
    {
        lock (stateLock)
        {
            if (!IsActive())
                return new PomodoroResponse(false, "❌ No pomodoro session is running.");
            const double skipRemainingMs = 1000;
            if (paused)
            {
                remainingMsAtPause = skipRemainingMs;
                phaseEndsAt = DateTime.MinValue;
                EnsureStatusTick();
            }
            else
            {
                ScheduleTimer(skipRemainingMs);
            }
            broadcast("skip", GetSnapshot());
            return new PomodoroResponse(true, $"⏭️ Skipping {PhaseLabel(phase)} — 1 second left.");
        }
    }

    public PomodoroResponse Stop()
    {
        lock (stateLock)
        {
            if (!IsActive())
                return new PomodoroResponse(false, "❌ No pomodoro session is running.");
            ResetToReady();
            broadcast("stop", GetSnapshot());
            return new PomodoroResponse(true, "🛑 Pomodoro session stopped.");
        }
    }

    public PomodoroResponse Reset()
    {
        lock (stateLock)
        {
            ResetToReady();
            broadcast("stop", GetSnapshot());
            return new PomodoroResponse(true, "🔄 Pomodoro reset.");
        }
    }

    public PomodoroResponse SetGoal(int totalPomodoros)
    {
        lock (stateLock)
        {
            if (totalPomodoros < 1)
                return new PomodoroResponse(false, "❌ The goal must be at least 1 pomodoro.");
            if (totalPomodoros < currentPomodoro)
                return new PomodoroResponse(false, $"❌ The goal can't be lower than the current pomodoro ({currentPomodoro}).");
            config.TotalPomodoros = totalPomodoros;
            broadcast("setGoal", GetSnapshot());
            if (!IsActive())
                return new PomodoroResponse(true, $"🎯 Goal set to {config.TotalPomodoros} pomodoros.");
            return new PomodoroResponse(true, $"🎯 Goal updated! Now on pomodoro {currentPomodoro}/{config.TotalPomodoros}.");
        }
    }

    public PomodoroResponse SetSession(int workMinutes, int breakMinutes)
    {
        lock (stateLock)
        {
            if (workMinutes < 1 || breakMinutes < 1)
                return new PomodoroResponse(false, "❌ Work and break minutes must each be at least 1.");
            config.WorkMinutes = workMinutes;
            config.BreakMinutes = breakMinutes;
            broadcast("setSession", GetSnapshot());
            if (!IsActive())
                return new PomodoroResponse(true, $"⚙️ Session set to {workMinutes}/{breakMinutes} (work/break minutes).");
            return new PomodoroResponse(true, $"⚙️ Session set to {workMinutes}/{breakMinutes} — applies from the next phase.");
        }
    }

    public PomodoroResponse SetCycle(int pomodoro)
    {
        lock (stateLock)
        {
            if (!IsActive())
                return new PomodoroResponse(false, "❌ No pomodoro session is running.");
            if (pomodoro < 1 || pomodoro > config.TotalPomodoros)
                return new PomodoroResponse(false, $"❌ The cycle must be between 1 and {config.TotalPomodoros}.");
            currentPomodoro = pomodoro;
            broadcast("setCycle", GetSnapshot());
            return new PomodoroResponse(true, $"🔄 Cycle updated! Now on pomodoro {currentPomodoro}/{config.TotalPomodoros}.");
        }
    }

    public PomodoroResponse SetTime(double durationMs)
    {
        lock (stateLock)
        {
            if (!IsActive())
                return new PomodoroResponse(false, "❌ No pomodoro session is running.");
            if (durationMs <= 0)
                return new PomodoroResponse(false, "❌ Time must be greater than zero.");
            ApplyRemainingTime(durationMs, "setTime");
            return new PomodoroResponse(true, $"⏱️ Timer set to {FormatRemaining(durationMs)} in {PhaseLabel(phase)}.");
        }
    }

    public PomodoroResponse AddTime(double deltaMs)
    {
        lock (stateLock)
        {
            if (!IsActive())
                return new PomodoroResponse(false, "❌ No pomodoro session is running.");
            if (deltaMs <= 0)
                return new PomodoroResponse(false, "❌ Time must be greater than zero.");
            double newRemainingMs = GetRemainingMs() + deltaMs;
            ApplyRemainingTime(newRemainingMs, "addTime");
            return new PomodoroResponse(true, $"⏱️ Added {FormatRemaining(deltaMs)} — {FormatRemaining(newRemainingMs)} left in {PhaseLabel(phase)}.");
        }
    }

    public PomodoroResponse SubtractTime(double deltaMs)
    {
        lock (stateLock)
        {
            if (!IsActive())
                return new PomodoroResponse(false, "❌ No pomodoro session is running.");
            if (deltaMs <= 0)
                return new PomodoroResponse(false, "❌ Time must be greater than zero.");
            double newRemainingMs = Math.Max(1000, GetRemainingMs() - deltaMs);
            ApplyRemainingTime(newRemainingMs, "subtractTime");
            return new PomodoroResponse(true, $"⏱️ Subtracted {FormatRemaining(deltaMs)} — {FormatRemaining(newRemainingMs)} left in {PhaseLabel(phase)}.");
        }
    }

    public PomodoroResponse Status()
    {
        lock (stateLock)
        {
            broadcast("status", GetSnapshot());
            if (!IsActive())
            {
                if (phase == PomodoroPhase.Finished)
                    return new PomodoroResponse(true, "🎉 Pomodoro session complete!");
                return new PomodoroResponse(true, $"💤 Ready for work — {config.WorkMinutes} min (use !timer start).");
            }
            double remainingMs = paused
                ? remainingMsAtPause
                : Math.Max(0, (phaseEndsAt - DateTime.UtcNow).TotalMilliseconds);
            if (paused)
                return new PomodoroResponse(true, $"⏸️ Pomodoro {currentPomodoro}/{config.TotalPomodoros} — {PhaseLabel(phase)} — paused with {FormatRemaining(remainingMs)} left.");
            return new PomodoroResponse(true, $"🍅 Pomodoro {currentPomodoro}/{config.TotalPomodoros} — {PhaseLabel(phase)} — {FormatRemaining(remainingMs)} remaining.");
        }
    }

#endregion
#region Phase Logic
    private double GetRemainingMs()
    {
        if (paused)
            return remainingMsAtPause;
        return Math.Max(0, (phaseEndsAt - DateTime.UtcNow).TotalMilliseconds);
    }

    private void ApplyRemainingTime(double durationMs, string eventName)
    {
        currentPhaseDurationMs = durationMs;
        if (paused)
        {
            remainingMsAtPause = durationMs;
            phaseEndsAt = DateTime.MinValue;
        }
        else
        {
            ScheduleTimer(durationMs);
        }
        broadcast(eventName, GetSnapshot());
    }

    private bool IsActive()
    {
        return currentPomodoro > 0
            && (phase == PomodoroPhase.Work || phase == PomodoroPhase.Break || phase == PomodoroPhase.LongBreak);
    }

    private bool IsLongBreakDue()
    {
        return config.LongBreakEvery > 0 && currentPomodoro % config.LongBreakEvery == 0;
    }

    private void EnterPhase(PomodoroPhase newPhase)
    {
        preWorkEndWarningFired = false;
        preBreakEndWarningFired = false;
        phase = newPhase;
        phaseStartedAtUtc = DateTime.UtcNow;
        currentPhaseDurationMs = GetPhaseDurationMs(newPhase);
        if (paused)
        {
            remainingMsAtPause = currentPhaseDurationMs;
            phaseEndsAt = DateTime.MinValue;
        }
        else
        {
            ScheduleTimer(currentPhaseDurationMs);
        }
        pendingPhaseEvent = newPhase;
    }

    // Phase events are deferred so actions run after the phase change is broadcast.
    private PomodoroPhase? pendingPhaseEvent;

    private void RaisePendingPhaseEvent()
    {
        if (pendingPhaseEvent == null)
            return;
        var p = pendingPhaseEvent.Value;
        pendingPhaseEvent = null;
        switch (p)
        {
            case PomodoroPhase.Work:
                onWorkStart();
                break;
            case PomodoroPhase.Break:
                onBreakStart();
                break;
            case PomodoroPhase.LongBreak:
                onLongBreakStart();
                break;
            case PomodoroPhase.Finished:
                onTimerEnd();
                break;
        }
    }

    private double GetPhaseDurationMs(PomodoroPhase p)
    {
        switch (p)
        {
            case PomodoroPhase.Work:
                return TimeSpan.FromMinutes(config.WorkMinutes).TotalMilliseconds;
            case PomodoroPhase.Break:
                return TimeSpan.FromMinutes(config.BreakMinutes).TotalMilliseconds;
            case PomodoroPhase.LongBreak:
                return TimeSpan.FromMinutes(config.LongBreakMinutes).TotalMilliseconds;
            default:
                return 0;
        }
    }

    private void AdvancePhase()
    {
        if (phase == PomodoroPhase.Work)
        {
            bool isLastPomodoro = currentPomodoro >= config.TotalPomodoros;
            if (isLastPomodoro && config.NoLastBreak)
            {
                Finish();
                return;
            }

            EnterPhase(IsLongBreakDue() ? PomodoroPhase.LongBreak : PomodoroPhase.Break);
        }
        else // Break or LongBreak
        {
            if (currentPomodoro >= config.TotalPomodoros)
            {
                Finish();
                return;
            }

            currentPomodoro++;
            EnterPhase(PomodoroPhase.Work);
        }
    }

    private void ResetToReady()
    {
        StopStatusTick();
        phase = PomodoroPhase.Work;
        currentPomodoro = 0;
        paused = false;
        flow = false;
        phaseEndsAt = DateTime.MinValue;
        phaseStartedAtUtc = DateTime.MinValue;
        currentPhaseDurationMs = GetPhaseDurationMs(PomodoroPhase.Work);
        preWorkEndWarningFired = false;
        preBreakEndWarningFired = false;
    }

    private void Finish()
    {
        // The status tick stops itself on the next callback. Disposing it here
        // can run from inside that callback.
        phase = PomodoroPhase.Finished;
        paused = false;
        flow = false;
        phaseEndsAt = DateTime.MinValue;
        phaseStartedAtUtc = DateTime.UtcNow;
        currentPhaseDurationMs = 0;
        pendingPhaseEvent = PomodoroPhase.Finished;
        persistTimerStatus(GetSnapshot());
    }

#endregion
#region Timer
    // phaseEndsAt is the only deadline. A 1s tick compares it to UtcNow, so the
    // session keeps running when the OBS browser source is hidden or closed.
    private void ScheduleTimer(double durationMs)
    {
        phaseEndsAt = DateTime.UtcNow.AddMilliseconds(durationMs);
        EnsureStatusTick();
    }

    private void EnsureStatusTick()
    {
        if (statusTickTimer == null)
            StartStatusTick();
    }

    private void StartStatusTick()
    {
        if (statusTickTimer != null)
            return;
        statusTickTimer = new System.Timers.Timer(250);
        statusTickTimer.AutoReset = true;
        statusTickTimer.Elapsed += (sender, e) => OnStatusTick();
        statusTickTimer.Start();
        persistTimerStatus(GetSnapshot());
    }

    private void StopStatusTick()
    {
        if (statusTickTimer != null)
        {
            statusTickTimer.Stop();
            statusTickTimer.Dispose();
            statusTickTimer = null;
        }
    }

    private int ticksSincePersist;

    private void OnStatusTick()
    {
        bool stopTick = false;
        lock (stateLock)
        {
            if (!IsActive())
            {
                stopTick = true;
            }
            else
            {
                // Warnings use the phase we're still in. Completing first would skip them.
                CheckPhaseEndWarnings();
                CompletePhaseIfDue();
                if (!IsActive())
                    stopTick = true;
                else if (++ticksSincePersist >= 4)
                {
                    ticksSincePersist = 0;
                    persistTimerStatus(GetSnapshot());
                }
            }
        }
        if (stopTick)
            StopStatusTick();
    }

    private void CheckPhaseEndWarnings()
    {
        if (paused)
            return;

        double remainingMs = GetRemainingMs();
        if (remainingMs <= 0)
            return;

        if (phase == PomodoroPhase.Work
            && config.EnablePreWorkEndAds
            && config.AdDurationSeconds > 0
            && !preWorkEndWarningFired)
        {
            double thresholdMs = TimeSpan.FromSeconds(config.AdDurationSeconds).TotalMilliseconds + 5000; // compensate for 5 seconds delay
            if (remainingMs <= thresholdMs)
            {
                preWorkEndWarningFired = true;
                onPreWorkEnd(config.AdDurationSeconds);
            }
        }

        if ((phase == PomodoroPhase.Break || phase == PomodoroPhase.LongBreak)
            && !preBreakEndWarningFired)
        {
            double thresholdMs = TimeSpan.FromSeconds(config.PreBreakEndWarningSeconds).TotalMilliseconds;
            if (remainingMs <= thresholdMs)
            {
                preBreakEndWarningFired = true;
                onPreBreakEnd();
            }
        }
    }

    private void CompletePhaseIfDue()
    {
        if (!IsActive() || paused || phaseEndsAt == DateTime.MinValue)
            return;
        if (DateTime.UtcNow < phaseEndsAt)
            return;

        AdvancePhase();
        broadcast(phase == PomodoroPhase.Finished ? "finish" : "phaseChange", GetSnapshot());
        RaisePendingPhaseEvent();
    }

#endregion
#region State Snapshot
    public PomodoroConfig GetConfig() => config;

    public Dictionary<string, object> GetTriggerArgs()
    {
        lock (stateLock)
        {
            return new Dictionary<string, object>
            {
                { "phase", PhaseKey(phase) },
                { "phaseLabel", PhaseLabel(phase) },
                { "pomodoro", currentPomodoro },
                { "totalPomodoros", config.TotalPomodoros },
                { "paused", paused },
                { "flow", flow },
                { "running", IsActive() },
                { "remainingMs", (long)GetRemainingMs() },
                { "workMinutes", config.WorkMinutes },
                { "breakMinutes", config.BreakMinutes },
                { "longBreakMinutes", config.LongBreakMinutes },
                { "adDurationSeconds", config.AdDurationSeconds },
                { "preBreakEndWarningSeconds", config.PreBreakEndWarningSeconds },
            };
        }
    }

    public object GetSnapshot()
    {
        double remainingMs;
        if (paused)
            remainingMs = remainingMsAtPause;
        else if (IsActive())
            remainingMs = Math.Max(0, (phaseEndsAt - DateTime.UtcNow).TotalMilliseconds);
        else if (phase == PomodoroPhase.Work)
            remainingMs = GetPhaseDurationMs(PomodoroPhase.Work);
        else
            remainingMs = 0;
        return new
        {
            phase = PhaseKey(phase),
            pomodoro = currentPomodoro,
            totalPomodoros = config.TotalPomodoros,
            paused = paused,
            flow = flow,
            running = IsActive(),
            // epoch ms the current phase ends at; null while paused/inactive (use remainingMs instead)
            endsAt = (!paused && IsActive()) ? (long?)new DateTimeOffset(phaseEndsAt).ToUnixTimeMilliseconds() : null,
            // epoch ms this phase started; the widget uses it to ignore stale events after OBS unhides the browser source
            phaseStartedAt = phaseStartedAtUtc == DateTime.MinValue ? (long?)null : (long?)new DateTimeOffset(phaseStartedAtUtc).ToUnixTimeMilliseconds(),
            asOf = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            remainingMs = (long)remainingMs,
            phaseDurationMs = (long)currentPhaseDurationMs,
            config = new
            {
                workMinutes = config.WorkMinutes,
                breakMinutes = config.BreakMinutes,
                longBreakMinutes = config.LongBreakMinutes,
                longBreakEvery = config.LongBreakEvery,
                totalPomodoros = config.TotalPomodoros,
                noLastBreak = config.NoLastBreak,
                browserSourceSound = config.BrowserSourceSound,
                enablePreWorkEndAds = config.EnablePreWorkEndAds,
                adDurationSeconds = config.AdDurationSeconds,
                preBreakEndWarningSeconds = config.PreBreakEndWarningSeconds,
            }
        };
    }

    private static string PhaseKey(PomodoroPhase p)
    {
        switch (p)
        {
            case PomodoroPhase.Work: return "work";
            case PomodoroPhase.Break: return "break";
            case PomodoroPhase.LongBreak: return "longBreak";
            case PomodoroPhase.Finished: return "finished";
            default: return "work";
        }
    }

    private static string PhaseLabel(PomodoroPhase p)
    {
        switch (p)
        {
            case PomodoroPhase.Work: return "work";
            case PomodoroPhase.Break: return "break";
            case PomodoroPhase.LongBreak: return "long break";
            case PomodoroPhase.Finished: return "finished";
            default: return "work";
        }
    }

    private static string FormatRemaining(double ms)
    {
        var ts = TimeSpan.FromMilliseconds(Math.Max(0, ms));
        return ts.TotalHours >= 1 ? $"{(int)ts.TotalHours}h {ts.Minutes}m {ts.Seconds}s" : $"{ts.Minutes}m {ts.Seconds}s";
    }
}

#endregion
#region Main Command Handler
public class CPHInline
{
    private const string TimerStatusGlobalVar = "timer-status";
    private static readonly string[] CustomTriggerCategories = { "RythonDev", "Pomodoro Timer" };

    private const string TriggerWorkStarted = "rythonPomodoroWorkStarted";
    private const string TriggerBreakStarted = "rythonPomodoroBreakStarted";
    private const string TriggerLongBreakStarted = "rythonPomodoroLongBreakStarted";
    private const string TriggerTimerEnded = "rythonPomodoroTimerEnded";
    private const string TriggerPreWorkEnd = "rythonPomodoroPreWorkEnd";
    private const string TriggerPreBreakEnd = "rythonPomodoroPreBreakEnd";
    private const string TriggerPaused = "rythonPomodoroPaused";
    private const string TriggerResumed = "rythonPomodoroResumed";
    private const string TriggerStopped = "rythonPomodoroStopped";
    private const string TriggerFlowStarted = "rythonPomodoroFlowStarted";
    private const string TriggerFlowEnded = "rythonPomodoroFlowEnded";

    private static PomodoroEngine engine;
    private static readonly object initLock = new object();
    public void Init()
    {
        lock (initLock)
        {
            if (engine == null)
                engine = new PomodoroEngine(Broadcast, PersistTimerStatus, OnWorkStart, OnBreakStart, OnLongBreakStart, OnTimerEnd, OnPreWorkEnd, OnPreBreakEnd);
        }

        RegisterCustomTriggers();

        // Recreate timer-status if it was deleted from Streamer.bot globals.
        EnsureTimerStatusGlobal(engine.GetSnapshot());
    }

    private void RegisterCustomTriggers()
    {
        CPH.RegisterCustomTrigger("Pomodoro Work Started", TriggerWorkStarted, CustomTriggerCategories);
        CPH.RegisterCustomTrigger("Pomodoro Break Started", TriggerBreakStarted, CustomTriggerCategories);
        CPH.RegisterCustomTrigger("Pomodoro Long Break Started", TriggerLongBreakStarted, CustomTriggerCategories);
        CPH.RegisterCustomTrigger("Pomodoro Timer Ended", TriggerTimerEnded, CustomTriggerCategories);
        CPH.RegisterCustomTrigger("Pomodoro Pre-Work End", TriggerPreWorkEnd, CustomTriggerCategories);
        CPH.RegisterCustomTrigger("Pomodoro Pre-Break End", TriggerPreBreakEnd, CustomTriggerCategories);
        CPH.RegisterCustomTrigger("Pomodoro Paused", TriggerPaused, CustomTriggerCategories);
        CPH.RegisterCustomTrigger("Pomodoro Resumed", TriggerResumed, CustomTriggerCategories);
        CPH.RegisterCustomTrigger("Pomodoro Stopped", TriggerStopped, CustomTriggerCategories);
        CPH.RegisterCustomTrigger("Pomodoro Flow Started", TriggerFlowStarted, CustomTriggerCategories);
        CPH.RegisterCustomTrigger("Pomodoro Flow Ended", TriggerFlowEnded, CustomTriggerCategories);
    }

    private void TriggerCustomEvent(string eventName, Dictionary<string, object> extraArgs = null)
    {
        var args = engine.GetTriggerArgs();
        if (extraArgs != null)
        {
            foreach (var kvp in extraArgs)
                args[kvp.Key] = kvp.Value;
        }
        CPH.TriggerCodeEvent(eventName, args);
    }

#region Events
    // Fired when a work session starts (including pomodoro 1 on !timer start).
    private void OnWorkStart()
    {
        var config = engine.GetConfig();
        if (!config.BrowserSourceSound)
        {
            CPH.PlaySound(config.WorkSoundFilePath);
        }

        TriggerCustomEvent(TriggerWorkStarted);
    }

    // Fired when a regular break starts.
    private void OnBreakStart()
    {
        var config = engine.GetConfig();
        if (!config.BrowserSourceSound)
        {
            CPH.PlaySound(config.BreakSoundFilePath);
        }

        TriggerCustomEvent(TriggerBreakStarted);
    }

    // Fired when a long break starts.
    private void OnLongBreakStart()
    {
        var config = engine.GetConfig();
        if (!config.BrowserSourceSound)
        {
            CPH.PlaySound(config.LongBreakSoundFilePath);
        }

        TriggerCustomEvent(TriggerLongBreakStarted);
    }

    // Fired when the full pomodoro run completes (all pomodoros done).
    private void OnTimerEnd()
    {
        var config = engine.GetConfig();
        if (!config.BrowserSourceSound)
        {
            CPH.PlaySound(config.EndSoundFilePath);
        }

        TriggerCustomEvent(TriggerTimerEnded);
    }

    // Fired once per work phase when remaining time crosses ad duration.
    // Custom trigger receives adDurationSeconds (30–180, step 30).
    private void OnPreWorkEnd(int adDurationSeconds)
    {
        TriggerCustomEvent(TriggerPreWorkEnd, new Dictionary<string, object>
        {
            { "adDurationSeconds", adDurationSeconds }
        });
    }

    // Fired once per break phase when remaining time crosses preBreakEndWarningSeconds.
    private void OnPreBreakEnd()
    {
        TriggerCustomEvent(TriggerPreBreakEnd);
    }
#endregion
#region Platform Helpers
    private static string SerializeTimerStatus(string eventName, object state)
    {
        return JsonConvert.SerializeObject(new { source = "rython-pomodoro-timer", @event = eventName, state = state });
    }

    private void Broadcast(string eventName, object state)
    {
        CPH.WebsocketBroadcastJson(SerializeTimerStatus(eventName, state));
        EnsureTimerStatusGlobal(state);

        switch (eventName)
        {
            case "pause":
                TriggerCustomEvent(TriggerPaused);
                break;
            case "resume":
                TriggerCustomEvent(TriggerResumed);
                break;
            case "stop":
                TriggerCustomEvent(TriggerStopped);
                break;
            case "flow":
                TriggerCustomEvent(TriggerFlowStarted);
                break;
            case "pomo":
                TriggerCustomEvent(TriggerFlowEnded);
                break;
        }
    }

    private void PersistTimerStatus(object state)
    {
        EnsureTimerStatusGlobal(state);
    }

    private void EnsureTimerStatusGlobal(object state)
    {
        CPH.SetGlobalVar(TimerStatusGlobalVar, SerializeTimerStatus("tick", state), true);
    }

    // Reads configuration from action arguments, falling back to PomodoroConfig defaults.
    // Set these as arguments on the Streamer.bot action to configure:
    //   workMinutes, breakMinutes, longBreakMinutes, longBreakEvery, totalPomodoros, noLastBreak,
    //   enablePreWorkEndAds, adDurationSeconds, preBreakEndWarningSeconds
    private static PomodoroConfig CopyConfig(PomodoroConfig source)
    {
        return new PomodoroConfig
        {
            WorkMinutes = source.WorkMinutes,
            BreakMinutes = source.BreakMinutes,
            LongBreakMinutes = source.LongBreakMinutes,
            LongBreakEvery = source.LongBreakEvery,
            TotalPomodoros = source.TotalPomodoros,
            NoLastBreak = source.NoLastBreak,
            BrowserSourceSound = source.BrowserSourceSound,
            WorkSoundFilePath = source.WorkSoundFilePath,
            BreakSoundFilePath = source.BreakSoundFilePath,
            LongBreakSoundFilePath = source.LongBreakSoundFilePath,
            EndSoundFilePath = source.EndSoundFilePath,
            EnablePreWorkEndAds = source.EnablePreWorkEndAds,
            AdDurationSeconds = source.AdDurationSeconds,
            PreBreakEndWarningSeconds = source.PreBreakEndWarningSeconds,
        };
    }

    private PomodoroConfig LoadConfig(PomodoroConfig baseConfig = null)
    {
        var config = CopyConfig(baseConfig ?? new PomodoroConfig());
        if (CPH.TryGetArg("workMinutes", out string workMinutes) && int.TryParse(workMinutes, out int work) && work > 0)
            config.WorkMinutes = work;
        if (CPH.TryGetArg("breakMinutes", out string breakMinutes) && int.TryParse(breakMinutes, out int brk) && brk > 0)
            config.BreakMinutes = brk;
        if (CPH.TryGetArg("longBreakMinutes", out string longBreakMinutes) && int.TryParse(longBreakMinutes, out int longBrk) && longBrk > 0)
            config.LongBreakMinutes = longBrk;
        if (CPH.TryGetArg("longBreakEvery", out string longBreakEvery) && int.TryParse(longBreakEvery, out int every) && every > 0)
            config.LongBreakEvery = every;
        if (CPH.TryGetArg("totalPomodoros", out string totalPomodoros) && int.TryParse(totalPomodoros, out int total) && total > 0)
            config.TotalPomodoros = total;
        if (CPH.TryGetArg("noLastBreak", out string noLastBreak) && bool.TryParse(noLastBreak, out bool noLast))
            config.NoLastBreak = noLast;
        if (CPH.TryGetArg("browserSourceSound", out string browserSourceSound) && bool.TryParse(browserSourceSound, out bool browserSound))
            config.BrowserSourceSound = browserSound;
        if (CPH.TryGetArg("workSoundFilePath", out string workSound) && !string.IsNullOrWhiteSpace(workSound))
            config.WorkSoundFilePath = workSound;
        if (CPH.TryGetArg("breakSoundFilePath", out string breakSound) && !string.IsNullOrWhiteSpace(breakSound))
            config.BreakSoundFilePath = breakSound;
        if (CPH.TryGetArg("longBreakSoundFilePath", out string longBreakSound) && !string.IsNullOrWhiteSpace(longBreakSound))
            config.LongBreakSoundFilePath = longBreakSound;
        if (CPH.TryGetArg("enablePreWorkEndAds", out string enablePreWorkEndAds) && bool.TryParse(enablePreWorkEndAds, out bool preWorkAds))
            config.EnablePreWorkEndAds = preWorkAds;
        if (CPH.TryGetArg("adDurationSeconds", out string adDurationSeconds) && int.TryParse(adDurationSeconds, out int adSeconds))
            config.AdDurationSeconds = NormalizeAdDurationSeconds(adSeconds);
        if (CPH.TryGetArg("preBreakEndWarningSeconds", out string preBreakEndWarningSeconds) && int.TryParse(preBreakEndWarningSeconds, out int warnSeconds) && warnSeconds >= 0)
            config.PreBreakEndWarningSeconds = warnSeconds;
        return config;
    }

    // Ad duration must be 0 (disabled) or 30–180 in 30-second steps.
    private static int NormalizeAdDurationSeconds(int seconds)
    {
        if (seconds <= 0)
            return 0;
        seconds = Math.Min(180, Math.Max(30, seconds));
        return ((seconds + 15) / 30) * 30;
    }

    private void Respond(string message)
    {
        CPH.TryGetArg("userType", out string platform);
        switch (platform)
        {
            case "twitch":
                CPH.TryGetArg("msgId", out string twitchMsgId);
                CPH.TwitchReplyToMessage(message, twitchMsgId);
                break;
            case "youtube":
                CPH.TryGetArg("user", out string YTUser);
                CPH.SendYouTubeMessage($"@{YTUser} {message}");
                break;
            case "kick":
                CPH.TryGetArg("user", out string kickUser);
                CPH.TryGetArg("msgId", out string kickMsgId);
                CPH.KickReplyToMessage($"@{kickUser} {message}", kickMsgId);
                break;
            default:
                break;
        }
    }

    // Parses the first word after the command (Streamer.bot puts it in "input0") as an integer.
    private bool TryGetIntInput(out int value)
    {
        value = 0;
        return CPH.TryGetArg("input0", out string input) && int.TryParse(input, out value);
    }

    // Parses mm:ss or hh:mm:ss from input0.
    private bool TryGetTimeInput(out double durationMs)
    {
        durationMs = 0;
        return CPH.TryGetArg("input0", out string input) && TryParseDuration(input, out durationMs);
    }

    private static bool TryParseDuration(string input, out double durationMs)
    {
        durationMs = 0;
        if (string.IsNullOrWhiteSpace(input))
            return false;
        string[] parts = input.Trim().Split(':');
        int hours = 0, minutes = 0, seconds = 0;
        if (parts.Length == 2)
        {
            if (!int.TryParse(parts[0], out minutes) || !int.TryParse(parts[1], out seconds))
                return false;
            if (minutes < 0 || seconds < 0 || seconds >= 60)
                return false;
        }
        else if (parts.Length == 3)
        {
            if (!int.TryParse(parts[0], out hours) || !int.TryParse(parts[1], out minutes) || !int.TryParse(parts[2], out seconds))
                return false;
            if (hours < 0 || minutes < 0 || seconds < 0 || minutes >= 60 || seconds >= 60)
                return false;
        }
        else
        {
            return false;
        }
        durationMs = TimeSpan.FromHours(hours).Add(TimeSpan.FromMinutes(minutes)).Add(TimeSpan.FromSeconds(seconds)).TotalMilliseconds;
        return durationMs > 0;
    }

#endregion
#region Commands
    public bool StartCommand()
    {
        var response = engine.Start(LoadConfig(engine.GetConfig()));
        Respond(response.Message);
        return response.Success;
    }

    public bool PauseCommand()
    {
        var response = engine.Pause();
        Respond(response.Message);
        return response.Success;
    }

    public bool ResumeCommand()
    {
        var response = engine.Resume();
        Respond(response.Message);
        return response.Success;
    }

    public bool FlowCommand()
    {
        var response = engine.Flow();
        Respond(response.Message);
        return response.Success;
    }

    public bool PomoCommand()
    {
        var response = engine.Pomo();
        Respond(response.Message);
        return response.Success;
    }

    public bool SkipCommand()
    {
        var response = engine.Skip();
        Respond(response.Message);
        return response.Success;
    }

    public bool StopCommand()
    {
        var response = engine.Stop();
        Respond(response.Message);
        return response.Success;
    }

    public bool ResetCommand()
    {
        var response = engine.Reset();
        Respond(response.Message);
        return response.Success;
    }

    public bool SetGoalCommand()
    {
        if (!TryGetIntInput(out int goal))
        {
            Respond("❌ Usage: !timer goal <number> (e.g. !timer goal 6)");
            return false;
        }

        var response = engine.SetGoal(goal);
        Respond(response.Message);
        return response.Success;
    }

    // Accepts "work/break" or "work:break" in minutes (e.g. 25/5 or 25:5).
    public bool SetSessionCommand()
    {
        int work = 0, brk = 0;
        string[] parts = CPH.TryGetArg("input0", out string input) && !string.IsNullOrWhiteSpace(input)
            ? input.Trim().Split('/', ':')
            : new string[0];
        if (parts.Length != 2 || !int.TryParse(parts[0], out work) || !int.TryParse(parts[1], out brk))
        {
            Respond("❌ Usage: !timer session <work>/<break> (e.g. !timer session 25/5 or !timer session 25:5)");
            return false;
        }

        var response = engine.SetSession(work, brk);
        Respond(response.Message);
        return response.Success;
    }

    public bool SetCycleCommand()
    {
        if (!TryGetIntInput(out int cycle))
        {
            Respond("❌ Usage: !timer cycle <number> (e.g. !timer cycle 2)");
            return false;
        }

        var response = engine.SetCycle(cycle);
        Respond(response.Message);
        return response.Success;
    }

    public bool SetTimeCommand()
    {
        if (!TryGetTimeInput(out double durationMs))
        {
            Respond("❌ Usage: !pomotime <mm:ss> or <hh:mm:ss> (e.g. !timer set 25:30 or !timer set 1:05:00)");
            return false;
        }

        var response = engine.SetTime(durationMs);
        Respond(response.Message);
        return response.Success;
    }

    public bool AddTimeCommand()
    {
        if (!TryGetTimeInput(out double durationMs))
        {
            Respond("❌ Usage: !timer add <mm:ss> or <hh:mm:ss> (e.g. !timer add 5:00 or !timer add 1:05:00)");
            return false;
        }

        var response = engine.AddTime(durationMs);
        Respond(response.Message);
        return response.Success;
    }

    public bool SubtractTimeCommand()
    {
        if (!TryGetTimeInput(out double durationMs))
        {
            Respond("❌ Usage: !timer sub <mm:ss> or <hh:mm:ss> (e.g. !timer sub 5:00 or !timer sub 1:05:00)");
            return false;
        }

        var response = engine.SubtractTime(durationMs);
        Respond(response.Message);
        return response.Success;
    }

    // Re-broadcasts current state to the widget and replies in chat.
    public bool StatusCommand()
    {
        var response = engine.Status();
        Respond(response.Message);
        return response.Success;
    }
#endregion
}
#endregion
