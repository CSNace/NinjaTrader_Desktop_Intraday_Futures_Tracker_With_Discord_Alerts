using System;
using System.Collections.Generic;
using System.Linq;
using NinjaTrader.Cbi;
using NinjaTrader.Data;
using NinjaTrader.NinjaScript;

namespace NinjaTrader.NinjaScript.AddOns
{
    public class LocalFuturesMonitor : AddOnBase
    {
      
        private const bool EnableBreakoutAlerts = true;
        private const bool EnableLevelCrossAlerts = true;
        private const bool EnableRevisitAlerts = true;
        private const int RevisitResetTicks = 2;
		
		private const int LeaderboardPrintSeconds = 60;
		private DateTime lastLeaderboardPrintTime = DateTime.MinValue;
		// A new high of day may force a leaderboard print/alert at most once per this many minutes.
		private const int HodCooldownMinutes = 20;
		// Minimum minutes between Discord/SMS leaderboard alerts caused only by a leader change.
		// Near-tied leaders can swap every tick, so this keeps those flips from spamming.
		private const int LeaderChangeMinGapMinutes = 15;
		private DateTime lastHodTriggerTime = DateTime.MinValue;

        // Trading day starts at Asia open (17:00 CT).
        private static DateTime GetTradingDayStart(DateTime time)
        {
            if (time.TimeOfDay >= new TimeSpan(17, 0, 0))
                return time.Date.AddHours(17);

            return time.Date.AddDays(-1).AddHours(17);
        }

        // =========================================================
        // ALERT DELIVERY
        // =========================================================
        private const bool EnableSoundAlerts = false;
        private const string AlertSoundFile = "Alert1.wav";
        private const bool EnableDiscordAlerts = true;
        private readonly string DiscordWebhookUrl = "";

        private const bool EnableSmsAlerts = true;
        private const bool SmsSessionComplete = true;
        private const bool SmsBreakouts = true;
        private const bool SmsRevisits = true;
        private const bool SmsPairLeaderChange = true;
        private const int SmsAlertCooldownSeconds = 1200;
        private const int SmsPairLeaderCooldownMinutes = 15;
        private const int SmsMinSecondsBetweenMessages = 5;
        private const int SmsMaxMessagesPerHour = 5;

        private const bool AlertSessionComplete = true;
        private const bool AlertBreakouts = true;
        private const bool AlertLevelCrosses = true;
        private const bool AlertRevisits = true;
        private const bool AlertPairLeaderChange = true;
        private const int AlertCooldownSeconds = 1200;
        private const int PairLeaderCooldownMinutes = 20;

        // =========================================================
        // PAIRS RETURN SETTINGS
        // =========================================================
        private const bool EnablePairsReturn = true;
        // The live leaderboard is DAILY only. Weekly history remains available
        // for the separate performance display, but never drives the leaderboard.
        private const bool PairUseWeeklyAnchor = false;
        // One-minute warm-up after the 17:00 CT / 18:00 ET trading-day reset.
        // With the 2-minute BarsRequest, the first completed bar after this
        // warm-up carries the opening trade in its Open field.
        private const int DailyAnchorWarmupMinutes = 0;
        // A 2-minute series should not combine instruments more than 4 minutes apart.
        private const int PairMaxBarSkewMinutes = 4;

        // First-warning threshold for each strategy's peak-to-current intraday drawdown.
        // Change this one value to adjust the warning without changing the tracking logic.
        private const double DrawLimitThresholdDollars = 200.0;
        // Draw-limit breaches are not recorded during the first N hours after the 17:00 CT reset
        // (the open is volatile). Peaks and drawdown numbers are still tracked the whole time.
        private const double DrawLimitIgnoreHours = 2.0;

        private const double QtyMNQ = 1.0;
        private const double QtyMES = 1.0;
        private const double QtyMGC = 1.0;
        private const double QtyMCL = 2.0;
        // private const double QtyMBT = 2.0;

        private const double MultMNQ = 2.0;
        private const double MultMES = 5.0;   // $5 per point
        private const double MultMGC = 10.0;
        private const double MultMCL = 100.0;
        // private const double MultMBT = 0.1;   // $0.10 per point (0.1 BTC)

        // MNQ + MES + MGC + MCL + MBT.
        // MNQ and MES are never placed in the same pair or trio (highly correlated).
        private readonly string[] contractNames =
        {
            "MNQ 12-26", "MES 12-26", "MGC 02-27", "MCL 01-27"
        };

        // Roots that must never appear together in a pair or trio.
        private static readonly HashSet<string> CorrelatedRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "MNQ", "MES"
        };

        private readonly List<Instrument> subscribedInstruments = new List<Instrument>();

        private readonly Dictionary<string, string> instrumentKeys =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        private readonly List<BarsRequest> barRequests = new List<BarsRequest>();
        private readonly Dictionary<string, double> lastPrices = new Dictionary<string, double>();
        private readonly Dictionary<string, int> lastBarIndexes = new Dictionary<string, int>();
        private readonly Dictionary<string, bool> barReady = new Dictionary<string, bool>();
        private readonly Dictionary<string, int> barsUpdateCallbackCounts = new Dictionary<string, int>();

        private readonly Dictionary<string, SessionState> activeSessions = new Dictionary<string, SessionState>();
        private readonly Dictionary<string, SessionState> previousSessions = new Dictionary<string, SessionState>();
        private readonly Dictionary<string, double> previousProcessedCloses = new Dictionary<string, double>();
        private readonly Dictionary<string, bool> revisitArmed = new Dictionary<string, bool>();

        // Completed-bar values are retained for historical performance replay only.
        private readonly Dictionary<string, double> pairLatestCloses = new Dictionary<string, double>();
        private readonly Dictionary<string, DateTime> pairLatestTimes = new Dictionary<string, DateTime>();
        private readonly Dictionary<string, double> pairHistoryDayAnchors = new Dictionary<string, double>();
        private readonly Dictionary<string, DateTime> pairHistoryDayAnchorStarts = new Dictionary<string, DateTime>();

        // Live Last-trade values drive the real-time daily leaderboard.
        private readonly Dictionary<string, double> pairLivePrices = new Dictionary<string, double>();
        private readonly Dictionary<string, DateTime> pairLiveTimes = new Dictionary<string, DateTime>();
        private readonly Dictionary<string, double> pairDailyAnchors = new Dictionary<string, double>();
        private readonly Dictionary<string, DateTime> pairDailyAnchorStarts = new Dictionary<string, DateTime>();
        private readonly Dictionary<string, string> pairDailyAnchorSources = new Dictionary<string, string>();
        private readonly Dictionary<string, DateTime> dailyAnchorWarmupObserved = new Dictionary<string, DateTime>();
        private readonly HashSet<string> dailyAnchorWarmupBlockLogged = new HashSet<string>();
        private readonly Dictionary<string, double> pairWeeklyAnchors = new Dictionary<string, double>();
        private readonly Dictionary<string, DateTime> pairWeeklyAnchorStarts = new Dictionary<string, DateTime>();

        private readonly Dictionary<string, SortedDictionary<DateTime, double>> pairHistoryDayPnl =
            new Dictionary<string, SortedDictionary<DateTime, double>>();

        private readonly Dictionary<string, SortedDictionary<DateTime, double>> pairHistoryWeekPnl =
            new Dictionary<string, SortedDictionary<DateTime, double>>();

        // =========================================================
        // ALERT DELIVERY STATE
        // =========================================================
        private System.Collections.Concurrent.BlockingCollection<AlertItem> alertQueue;
        private System.Threading.Thread alertThread;
        private System.Collections.Concurrent.BlockingCollection<AlertItem> smsQueue;
        private System.Threading.Thread smsThread;

        private readonly Dictionary<string, DateTime> alertLastSent = new Dictionary<string, DateTime>();
        private readonly Dictionary<string, DateTime> smsLastQueuedByKey = new Dictionary<string, DateTime>();
        private readonly Queue<DateTime> smsQueuedTimes = new Queue<DateTime>();

        private readonly object alertLock = new object();

        private string discordUrl = "";
        private SmsSettings smsSettings;
        private string lastAnnouncedLeader;
        private DateTime lastLeaderAlertTime = DateTime.MinValue;

        private readonly HashSet<string> pairHistoryLoaded = new HashSet<string>();
        private DateTime lastPairsReportTime = DateTime.MinValue;
        private DateTime lastDailyAnchorSyncLog = DateTime.MinValue;
        private DateTime lastLeaderboardAlertTime = DateTime.MinValue;
        private string lastLeaderboardLeaderKey;
        private const int LeaderboardAlertIntervalMinutes = 15;

        // =========================================================
        // TRIO RETURN LEADERBOARD SETTINGS
        // =========================================================
        private const bool EnableTrioReturn = true;
        private const int TrioShowTopN = 4;
        private const bool TrioOnlyAboveZero = true;
        private const bool TrioFlipToWinningSide = true;
        private const int TrioLeaderboardIntervalMinutes = 15;
        private DateTime lastTrioLeaderboardAlertTime = DateTime.MinValue;
        private string lastTrioLeaderboardLeaderKey;

        // Display filter only. All strategies continue to be calculated and tracked.
        private const double LeaderboardDisplayMinimum = 0.0;
        private const int PairShowTopN = 4;

        // true = single legs (MNQ/MES/MGC/MCL/MBT) can also set the high of day.
        // false = only pair spreads (and trios, if enabled below) count toward it.
        private const bool HighOfDayIncludesSingles = true;

        // true = trio combinations can also set the high of day.
        private const bool HighOfDayIncludesTrios = true;

        // High-of-day marker (largest trio / pair / single of the trading day)
        private string highOfDayPair;
        private double highOfDayValue;
        private DateTime highOfDayTime = DateTime.MinValue;
        private DateTime highOfDayTradingDay = DateTime.MinValue;

        // Per-label peak for the trading day (trailing drawdown from each row's own best).
        private readonly Dictionary<string, double> labelPeaks = new Dictionary<string, double>();
        private readonly Dictionary<string, DateTime> labelPeakTimes = new Dictionary<string, DateTime>();
        // First time each strategy falls DrawLimitThresholdDollars below its own intraday peak.
        // Once recorded, the breach time remains for the rest of that trading day.
        private readonly Dictionary<string, DateTime> labelDrawLimitTimes = new Dictionary<string, DateTime>();
        private DateTime labelPeaksTradingDay = DateTime.MinValue;

        private readonly object priceLock = new object();
        private readonly object barLock = new object();
        private readonly object sessionLock = new object();
        private readonly object pairsLock = new object();

        private TimeZoneInfo centralTimeZone;

        private class AlertItem
        {
            public string Message;
            public bool Sound;
            public bool Discord;
        }

        private class SmsSettings
        {
            public bool Enabled;
            public string AccountSid = "";
            public string AuthToken = "";
            public string FromNumber = "";
            public string ToNumber = "";
            public string ConfigPath = "";

            public bool IsValid
            {
                get
                {
                    return Enabled &&
                        !string.IsNullOrWhiteSpace(AccountSid) &&
                        !string.IsNullOrWhiteSpace(AuthToken) &&
                        !string.IsNullOrWhiteSpace(FromNumber) &&
                        !string.IsNullOrWhiteSpace(ToNumber);
                }
            }
        }

        private class SessionState
        {
            public string InstrumentName;
            public string SessionName;
            public DateTime StartTime;
            public DateTime EndTime;
            public DateTime LastBarTime;
            public double Open;
            public double High;
            public double Low;
            public double Close;
            public long Volume;

            public void AddBar(
                DateTime time,
                double open,
                double high,
                double low,
                double close,
                long volume)
            {
                if (time < StartTime || time > EndTime || time <= LastBarTime)
                    return;

                High = Math.Max(High, high);
                Low = Math.Min(Low, low);
                Close = close;
                Volume += volume;
                LastBarTime = time;
            }
        }

        protected override void OnStateChange()
        {
            if (State == State.SetDefaults)
            {
                Description = "Local micro futures monitor with session events and pairs-return ranking";
                Name = "LocalFuturesMonitor";
            }
            else if (State == State.Active)
            {
                centralTimeZone = TimeZoneInfo.FindSystemTimeZoneById("Central Standard Time");

                Print("CONTRACTS | " + string.Join(", ", contractNames));

                lock (instrumentKeys)
                    instrumentKeys.Clear();

                PerformanceDataStore.SetStatus(
                    "Requesting 15 days of 2-minute history for " +
                    string.Join(", ", contractNames) + "...");

                lock (pairsLock)
                {
                    pairHistoryDayPnl.Clear();
                    pairHistoryWeekPnl.Clear();
                    pairHistoryLoaded.Clear();
                    pairDailyAnchors.Clear();
                    pairDailyAnchorStarts.Clear();
                    pairDailyAnchorSources.Clear();
                    dailyAnchorWarmupObserved.Clear();
                    dailyAnchorWarmupBlockLogged.Clear();
                    pairHistoryDayAnchors.Clear();
                    pairHistoryDayAnchorStarts.Clear();
                    pairLivePrices.Clear();
                    pairLiveTimes.Clear();
                    pairWeeklyAnchors.Clear();
                    pairWeeklyAnchorStarts.Clear();
                    pairLatestCloses.Clear();
                    pairLatestTimes.Clear();
                    lastPairsReportTime = DateTime.MinValue;
                    lastDailyAnchorSyncLog = DateTime.MinValue;
                    lastLeaderboardAlertTime = DateTime.MinValue;
                    lastLeaderboardLeaderKey = null;
                    lastTrioLeaderboardAlertTime = DateTime.MinValue;
                    lastHodTriggerTime = DateTime.MinValue;
                    lastTrioLeaderboardLeaderKey = null;

                    highOfDayPair = null;
                    highOfDayValue = 0;
                    highOfDayTime = DateTime.MinValue;
                    highOfDayTradingDay = DateTime.MinValue;

                    labelPeaks.Clear();
                    labelPeakTimes.Clear();
                    labelDrawLimitTimes.Clear();
                    labelPeaksTradingDay = DateTime.MinValue;
                }

                PerformanceDataStore.Clear();

                lastAnnouncedLeader = null;
                lastLeaderAlertTime = DateTime.MinValue;

                lock (alertLock)
                {
                    alertLastSent.Clear();
                    smsLastQueuedByKey.Clear();
                    smsQueuedTimes.Clear();
                }

                // Start exactly one alert worker and one SMS worker.
                StartAlertWorker();

                // Send a Discord startup test immediately.
                string startupTime = TimeZoneInfo.ConvertTime(
                    DateTime.UtcNow, centralTimeZone).ToString("yyyy-MM-dd HH:mm:ss") + " CT";

                string startupMessage =
                    "**LocalFuturesMonitor STARTED**\n" +
                    "**Time:** " + startupTime + "\n" +
                    "**Contracts:** " + string.Join(", ", contractNames) + "\n" +
                    "**Pairs Return:** " + (EnablePairsReturn ? "ON" : "OFF") + "\n" +
                    "**Trio Return:** " + (EnableTrioReturn ? "ON" : "OFF") + "\n" +
                    "**Trio leaderboard interval:** " + TrioLeaderboardIntervalMinutes + " minutes\n" +
                    "**Leaderboard alerts:** " +
                    (EnablePairsReturn && AlertPairLeaderChange ? "ON" : "OFF") + "\n" +
                    "**Leaderboard interval:** " + LeaderboardAlertIntervalMinutes + " minutes\n" +
                    "**Note:** MNQ and MES are excluded from the same pairs/trios";

                if (EnableDiscordAlerts && !string.IsNullOrEmpty(discordUrl))
                {
                    Notify("STARTUP|" + startupTime, startupMessage, 0, false);
                    Print("DISCORD | Startup test queued.");
                }
                else
                {
                    Print("DISCORD | Startup test NOT sent: Discord is disabled or no webhook URL was found.");
                }

                Print("LocalFuturesMonitor: Starting.");
                Print("FEATURES | Breakouts: " + EnableBreakoutAlerts +
                      " | Level crosses: " + EnableLevelCrossAlerts +
                      " | Revisits: " + EnableRevisitAlerts +
                      " | Pairs Return: " + EnablePairsReturn +
                      " | Trio Return: " + EnableTrioReturn +
                      " | Pair anchor: DAILY 18:00 ET | Warm-up: " + DailyAnchorWarmupMinutes +
                      "m | Leaderboard mark: LIVE LAST | Weekly anchor: history only");
                Print("CORRELATION RULE | MNQ and MES will never appear together in any pair or trio.");

                foreach (string contractName in contractNames)
                {
                    try
                    {
                        Instrument instrument = Instrument.GetInstrument(contractName);

                        if (instrument == null)
                        {
                            Print("ERROR: Instrument not found: " + contractName);
                            PerformanceDataStore.SetStatus(
                                "ERROR: instrument not found: " + contractName +
                                ". Check that this contract exists in NinjaTrader's instrument list.");
                            continue;
                        }

                        lock (instrumentKeys)
                            instrumentKeys[instrument.FullName] = contractName;

                        Print("INSTRUMENT | requested " + contractName +
                              " -> NinjaTrader FullName: " + instrument.FullName);

                        SubscribeToPrices(instrument);
                        StartBarsRequest(instrument);
                        StartDailyAnchorBarsRequest(instrument);
                    }
                    catch (Exception ex)
                    {
                        Print("Setup error for " + contractName + ": " + ex.Message);
                        PerformanceDataStore.SetStatus(
                            "Setup error for " + contractName + ": " + ex.Message);
                    }
                }
            }
            else if (State == State.Terminated)
            {
                lock (subscribedInstruments)
                {
                    foreach (Instrument instrument in subscribedInstruments)
                        instrument.MarketData.Update -= OnMarketData;

                    subscribedInstruments.Clear();
                }

                lock (barLock)
                {
                    foreach (BarsRequest request in barRequests)
                    {
                        request.Update -= OnBarsUpdate;
                        request.Dispose();
                    }

                    barRequests.Clear();
                    lastBarIndexes.Clear();
                    barReady.Clear();
                    barsUpdateCallbackCounts.Clear();
                }

                lock (priceLock)
                    lastPrices.Clear();

                lock (sessionLock)
                {
                    activeSessions.Clear();
                    previousSessions.Clear();
                    previousProcessedCloses.Clear();
                    revisitArmed.Clear();
                }

                lock (pairsLock)
                {
                    pairLatestCloses.Clear();
                    pairLatestTimes.Clear();
                    pairDailyAnchors.Clear();
                    pairDailyAnchorStarts.Clear();
                    pairDailyAnchorSources.Clear();
                    dailyAnchorWarmupObserved.Clear();
                    dailyAnchorWarmupBlockLogged.Clear();
                    pairHistoryDayAnchors.Clear();
                    pairHistoryDayAnchorStarts.Clear();
                    pairLivePrices.Clear();
                    pairLiveTimes.Clear();
                    pairWeeklyAnchors.Clear();
                    pairWeeklyAnchorStarts.Clear();
                    pairHistoryDayPnl.Clear();
                    pairHistoryWeekPnl.Clear();
                    pairHistoryLoaded.Clear();
                    lastPairsReportTime = DateTime.MinValue;
                    lastDailyAnchorSyncLog = DateTime.MinValue;
                    lastLeaderboardAlertTime = DateTime.MinValue;
                    lastLeaderboardLeaderKey = null;
                    lastTrioLeaderboardAlertTime = DateTime.MinValue;
                    lastHodTriggerTime = DateTime.MinValue;
                    lastTrioLeaderboardLeaderKey = null;

                    highOfDayPair = null;
                    highOfDayValue = 0;
                    highOfDayTime = DateTime.MinValue;
                    highOfDayTradingDay = DateTime.MinValue;

                    labelPeaks.Clear();
                    labelPeakTimes.Clear();
                    labelDrawLimitTimes.Clear();
                    labelPeaksTradingDay = DateTime.MinValue;
                }

                StopAlertWorker();
                Print("LocalFuturesMonitor: Stopped.");
            }
        }

        // =========================================================
        // ALERT PLUMBING
        // =========================================================
        private string KeyFor(string fullName)
        {
            string key;

            lock (instrumentKeys)
                return instrumentKeys.TryGetValue(fullName, out key) ? key : fullName;
        }

        private void StartAlertWorker()
        {
            discordUrl = ResolveDiscordUrl();

            if (discordUrl.Length > 0 &&
                !discordUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                Print("DISCORD | Webhook URL ignored: it must start with https://");
                discordUrl = "";
            }

            bool discordOn = EnableDiscordAlerts && discordUrl.Length > 0;

            smsSettings = ResolveSmsSettings();
            bool smsOn = EnableSmsAlerts && smsSettings != null && smsSettings.IsValid;

            if (EnableSmsAlerts && !smsOn)
            {
                Print("SMS | OFF (missing/invalid configuration, or Enabled=false). Expected: " +
                    System.IO.Path.Combine(
                        NinjaTrader.Core.Globals.UserDataDir, "twilio_sms.txt"));
            }

            alertQueue = new System.Collections.Concurrent.BlockingCollection<AlertItem>(500);
            System.Collections.Concurrent.BlockingCollection<AlertItem> queue = alertQueue;

            alertThread = new System.Threading.Thread(() => AlertWorker(queue));
            alertThread.IsBackground = true;
            alertThread.Name = "LocalFuturesMonitor.Alerts";
            alertThread.Start();

            smsQueue = new System.Collections.Concurrent.BlockingCollection<AlertItem>(200);
            System.Collections.Concurrent.BlockingCollection<AlertItem> smsWorkQueue = smsQueue;

            smsThread = new System.Threading.Thread(() => SmsAlertWorker(smsWorkQueue));
            smsThread.IsBackground = true;
            smsThread.Name = "LocalFuturesMonitor.SMS";
            smsThread.Start();

            Print("ALERTS | Sound: " + (EnableSoundAlerts ? "ON" : "OFF") +
                  " | Discord: " + (discordOn ? "ON" :
                      (EnableDiscordAlerts ? "OFF (no webhook URL found)" : "OFF")) +
                  " | SMS: " + (smsOn ? "ON" : "OFF") +
                  (smsOn ? " | SMS cap: " + SmsMaxMessagesPerHour +
                      "/hour, min spacing " + SmsMinSecondsBetweenMessages + "s" : ""));
        }

        private void StopAlertWorker()
        {
            try { if (alertQueue != null) alertQueue.CompleteAdding(); } catch { }
            try { if (smsQueue != null) smsQueue.CompleteAdding(); } catch { }

            alertThread = null;
            smsThread = null;
        }

        private string ResolveDiscordUrl()
        {
            if (!string.IsNullOrWhiteSpace(DiscordWebhookUrl))
                return DiscordWebhookUrl.Trim();

            try
            {
                string path = System.IO.Path.Combine(
                    NinjaTrader.Core.Globals.UserDataDir, "discord_webhook.txt");

                if (System.IO.File.Exists(path))
                    return System.IO.File.ReadAllText(path).Trim();
            }
            catch (Exception ex)
            {
                Print("DISCORD | Could not read discord_webhook.txt: " + ex.Message);
            }

            return "";
        }

        private SmsSettings ResolveSmsSettings()
        {
            SmsSettings settings = new SmsSettings();

            string path = System.IO.Path.Combine(
                NinjaTrader.Core.Globals.UserDataDir, "twilio_sms.txt");

            settings.ConfigPath = path;

            try
            {
                if (!System.IO.File.Exists(path))
                    return settings;

                foreach (string rawLine in System.IO.File.ReadAllLines(path))
                {
                    string line = rawLine.Trim();

                    if (line.Length == 0 || line.StartsWith("#") || line.StartsWith(";"))
                        continue;

                    int equals = line.IndexOf('=');
                    if (equals <= 0)
                        continue;

                    string key = line.Substring(0, equals).Trim();
                    string value = line.Substring(equals + 1).Trim();

                    if (key.Equals("Enabled", StringComparison.OrdinalIgnoreCase))
                        settings.Enabled =
                            value.Equals("true", StringComparison.OrdinalIgnoreCase) ||
                            value == "1" ||
                            value.Equals("yes", StringComparison.OrdinalIgnoreCase);
                    else if (key.Equals("AccountSid", StringComparison.OrdinalIgnoreCase))
                        settings.AccountSid = value;
                    else if (key.Equals("AuthToken", StringComparison.OrdinalIgnoreCase))
                        settings.AuthToken = value;
                    else if (key.Equals("FromNumber", StringComparison.OrdinalIgnoreCase))
                        settings.FromNumber = value;
                    else if (key.Equals("ToNumber", StringComparison.OrdinalIgnoreCase))
                        settings.ToNumber = value;
                }
            }
            catch (Exception ex)
            {
                Print("SMS | Could not read twilio_sms.txt: " + ex.Message);
            }

            return settings;
        }

        private void AlertWorker(
            System.Collections.Concurrent.BlockingCollection<AlertItem> queue)
        {
            try
            {
                foreach (AlertItem item in queue.GetConsumingEnumerable())
                {
                    if (item.Sound)
                        PlayAlertSound();

                    if (item.Discord)
                    {
                        SendDiscord(item.Message);
                        System.Threading.Thread.Sleep(1100);
                    }
                }
            }
            catch (Exception ex)
            {
                Print("ALERT WORKER ERROR | " + ex.Message);
            }
        }

        private void SmsAlertWorker(
            System.Collections.Concurrent.BlockingCollection<AlertItem> queue)
        {
            try
            {
                foreach (AlertItem item in queue.GetConsumingEnumerable())
                {
                    SendTwilioSms(item.Message);

                    if (SmsMinSecondsBetweenMessages > 0)
                        System.Threading.Thread.Sleep(SmsMinSecondsBetweenMessages * 1000);
                }
            }
            catch (Exception ex)
            {
                Print("SMS WORKER ERROR | " + ex.Message);
            }
        }

        private bool SmsEnabledForKey(string key)
        {
            if (!EnableSmsAlerts || smsSettings == null ||
                !smsSettings.IsValid || string.IsNullOrEmpty(key))
                return false;

            if (key.StartsWith("SESSION|", StringComparison.Ordinal))
                return SmsSessionComplete && AlertSessionComplete;

            if (key.StartsWith("LEVEL|BREAKOUT", StringComparison.Ordinal))
                return SmsBreakouts && AlertBreakouts;

            if (key.StartsWith("LEVEL|LEVEL_REVISIT", StringComparison.Ordinal))
                return SmsRevisits && AlertRevisits;

            if (key.StartsWith("LEADERBOARD|", StringComparison.Ordinal))
                return true;

            if (key.StartsWith("LEADER|", StringComparison.Ordinal))
                return SmsPairLeaderChange && AlertPairLeaderChange;

            return false;
        }

        private bool TryReserveSms(string key)
        {
            DateTime now = DateTime.UtcNow;

            lock (alertLock)
            {
                DateTime last;

                // A new high of day (LEADERBOARD|HOD|...) bypasses the SMS cooldown.
                // The hourly cap and minimum spacing between messages still apply.
                int cooldown =
                    key.StartsWith("LEADERBOARD|HOD|", StringComparison.Ordinal)
                    ? 0
                    : (key.StartsWith("LEADER|", StringComparison.Ordinal) ||
                       key.StartsWith("LEADERBOARD|", StringComparison.Ordinal))
                        ? SmsPairLeaderCooldownMinutes * 60
                        : key.StartsWith("LEVEL|LEVEL_REVISIT|", StringComparison.Ordinal)
                            ? 900
                            : SmsAlertCooldownSeconds;

                if (cooldown > 0 &&
                    smsLastQueuedByKey.TryGetValue(key, out last) &&
                    (now - last).TotalSeconds < cooldown)
                    return false;

                while (smsQueuedTimes.Count > 0 &&
                    (now - smsQueuedTimes.Peek()).TotalHours >= 1.0)
                    smsQueuedTimes.Dequeue();

                if (smsQueuedTimes.Count >= SmsMaxMessagesPerHour)
                {
                    Print("SMS RATE LIMIT | dropped alert; rolling cap is " +
                          SmsMaxMessagesPerHour + " messages/hour.");
                    return false;
                }

                smsLastQueuedByKey[key] = now;
                smsQueuedTimes.Enqueue(now);
                return true;
            }
        }

        private void SendTwilioSms(string message)
        {
            SmsSettings settings = smsSettings;
            if (settings == null || !settings.IsValid)
                return;

            try
            {
                string endpoint =
                    "https://api.twilio.com/2010-04-01/Accounts/" +
                    Uri.EscapeDataString(settings.AccountSid) + "/Messages.json";

                System.Net.ServicePointManager.SecurityProtocol |=
                    System.Net.SecurityProtocolType.Tls12;

                using (SmsWebClient client = new SmsWebClient())
                {
                    client.Encoding = System.Text.Encoding.UTF8;

                    string credentials = Convert.ToBase64String(
                        System.Text.Encoding.UTF8.GetBytes(
                            settings.AccountSid + ":" + settings.AuthToken));

                    client.Headers[System.Net.HttpRequestHeader.Authorization] =
                        "Basic " + credentials;

                    client.Headers[System.Net.HttpRequestHeader.ContentType] =
                        "application/x-www-form-urlencoded";

                    client.Headers[System.Net.HttpRequestHeader.UserAgent] =
                        "LocalFuturesMonitor/1.0";

                    string body = CleanSmsBody(message);

                    string form =
                        "To=" + Uri.EscapeDataString(settings.ToNumber) +
                        "&From=" + Uri.EscapeDataString(settings.FromNumber) +
                        "&Body=" + Uri.EscapeDataString(body);

                    string response = client.UploadString(endpoint, "POST", form);

                    Print("SMS | Twilio accepted message. Response length: " +
                          (response == null ? 0 : response.Length));
                }
            }
            catch (System.Net.WebException ex)
            {
                string detail = ex.Message;

                try
                {
                    if (ex.Response != null)
                    {
                        using (System.IO.StreamReader reader =
                            new System.IO.StreamReader(ex.Response.GetResponseStream()))
                            detail += " | " + reader.ReadToEnd();
                    }
                }
                catch { }

                Print("SMS ERROR | Twilio request failed: " + detail);
            }
            catch (Exception ex)
            {
                Print("SMS ERROR | Twilio request failed: " + ex.Message);
            }
        }

        private static string CleanSmsBody(string message)
        {
            if (string.IsNullOrEmpty(message))
                return "LocalFuturesMonitor alert";

            string clean = message.Replace("**", "").Replace("`", "")
                .Replace("\r", " ").Replace("\n", " ");

            if (clean.Length > 1400)
                clean = clean.Substring(0, 1397) + "...";

            return clean;
        }

        private sealed class SmsWebClient : System.Net.WebClient
        {
            protected override System.Net.WebRequest GetWebRequest(Uri address)
            {
                System.Net.WebRequest request = base.GetWebRequest(address);
                request.Timeout = 10000;

                System.Net.HttpWebRequest http = request as System.Net.HttpWebRequest;
                if (http != null)
                    http.ReadWriteTimeout = 10000;

                return request;
            }
        }

        private void PlayAlertSound()
        {
            try
            {
                string path = System.IO.Path.Combine(
                    NinjaTrader.Core.Globals.InstallDir, "sounds", AlertSoundFile);

                if (System.IO.File.Exists(path))
                {
                    using (System.Media.SoundPlayer player =
                        new System.Media.SoundPlayer(path))
                        player.PlaySync();
                }
                else
                {
                    System.Media.SystemSounds.Asterisk.Play();
                }
            }
            catch { }
        }

        private void SendDiscord(string message)
        {
            if (string.IsNullOrEmpty(discordUrl))
                return;

            try
            {
                if (message.Length > 1900)
                    message = message.Substring(0, 1900);

                System.Net.ServicePointManager.SecurityProtocol |=
                    System.Net.SecurityProtocolType.Tls12;

                using (System.Net.WebClient client = new System.Net.WebClient())
                {
                    client.Encoding = System.Text.Encoding.UTF8;
                    client.Headers[System.Net.HttpRequestHeader.ContentType] = "application/json";
                    client.Headers[System.Net.HttpRequestHeader.UserAgent] = "LocalFuturesMonitor/1.0";

                    client.UploadString(
                        discordUrl,
                        "POST",
                        "{\"content\":\"" + JsonEscape(message) +
                        "\",\"allowed_mentions\":{\"parse\":[]}}");
                }
            }
            catch (Exception ex)
            {
                Print("DISCORD ERROR | " + ex.Message);
            }
        }

        private void Notify(
            string key,
            string message,
            int cooldownSeconds,
            bool sound = true)
        {
            if (SmsEnabledForKey(key) && TryReserveSms(key))
            {
                try
                {
                    System.Collections.Concurrent.BlockingCollection<AlertItem> smsWork = smsQueue;

                    if (smsWork != null && !smsWork.IsAddingCompleted)
                    {
                        if (!smsWork.TryAdd(new AlertItem { Message = message }))
                            Print("SMS | Queue full; alert was dropped.");
                    }
                }
                catch (Exception ex)
                {
                    Print("SMS | Could not queue alert: " + ex.Message);
                }
            }

            bool discord = EnableDiscordAlerts && !string.IsNullOrEmpty(discordUrl);
            bool playSound = EnableSoundAlerts && sound;

            if (!discord && !playSound)
                return;

            lock (alertLock)
            {
                DateTime now = DateTime.UtcNow;
                DateTime last;

                if (cooldownSeconds > 0 &&
                    alertLastSent.TryGetValue(key, out last) &&
                    (now - last).TotalSeconds < cooldownSeconds)
                    return;

                alertLastSent[key] = now;
            }

            try
            {
                System.Collections.Concurrent.BlockingCollection<AlertItem> queue = alertQueue;

                if (queue != null && !queue.IsAddingCompleted)
                    queue.TryAdd(new AlertItem
                    {
                        Message = message,
                        Sound = playSound,
                        Discord = discord
                    });
            }
            catch { }
        }

        private static string JsonEscape(string text)
        {
            System.Text.StringBuilder sb =
                new System.Text.StringBuilder(text.Length + 16);

            foreach (char c in text)
            {
                switch (c)
                {
                    case '\\': sb.Append("\\\\"); break;
                    case '"': sb.Append("\\\""); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < ' ')
                            sb.Append("\\u").Append(((int)c).ToString("x4"));
                        else
                            sb.Append(c);
                        break;
                }
            }

            return sb.ToString();
        }

        private static string FormatPrice(double value)
        {
            return value.ToString(
                "F2", System.Globalization.CultureInfo.InvariantCulture);
        }

        private static string FormatDollar(double value)
        {
            return value.ToString(
                "$#,##0;-$#,##0",
                System.Globalization.CultureInfo.InvariantCulture);
        }

        private static string ShortName(string fullName)
        {
            return string.IsNullOrEmpty(fullName) ? "" : fullName.Split(' ')[0];
        }

        // =========================================================
        // FRONT-MONTH BITCOIN (kept for reference / future use)
        // =========================================================
        private static DateTime LastFridayOfMonth(DateTime anyDayInMonth)
        {
            DateTime day = new DateTime(
                anyDayInMonth.Year, anyDayInMonth.Month, 1)
                .AddMonths(1).AddDays(-1);

            while (day.DayOfWeek != DayOfWeek.Friday)
                day = day.AddDays(-1);

            return day;
        }

        private static string FrontMonthBitcoinContract(DateTime todayCentral)
        {
            DateTime month = new DateTime(todayCentral.Year, todayCentral.Month, 1);

            if (todayCentral.Date >= LastFridayOfMonth(month))
                month = month.AddMonths(1);

            return "MBT " + month.ToString(
                "MM-yy", System.Globalization.CultureInfo.InvariantCulture);
        }

        private void SubscribeToPrices(Instrument instrument)
        {
            if (instrument.Dispatcher.HasShutdownStarted)
                return;

            instrument.Dispatcher.InvokeAsync(() =>
            {
                if (State != State.Active)
                    return;

                lock (subscribedInstruments)
                {
                    if (subscribedInstruments.Contains(instrument))
                        return;

                    instrument.MarketData.Update += OnMarketData;
                    subscribedInstruments.Add(instrument);
                }

                Print("Price subscription active: " + instrument.FullName);
            });
        }

        private void OnMarketData(object sender, MarketDataEventArgs e)
        {
            if (e.MarketDataType != MarketDataType.Last || e.Instrument == null)
                return;

            string name = KeyFor(e.Instrument.FullName);
            double price = e.Price;
            bool changed;

            lock (priceLock)
            {
                if (!lastPrices.TryGetValue(name, out double previousPrice))
                {
                    lastPrices[name] = price;
                    changed = true;
                }
                else
                {
                    changed = price != previousPrice;
                    if (changed)
                        lastPrices[name] = price;
                }
            }

            // Use actual Last events for live returns and the daily anchor.
            // The same timestamp conversion used for bar data keeps all
            // instruments on the monitor's Central-time clock.
            DateTime eventTimeCentral = ToCentralTime(e.Time);
            if (EnablePairsReturn)
                UpdatePairsReturn(name, eventTimeCentral, price, price, true, true);

            if (changed)
                Print(name + " | PRICE | Raw event time: " +
                    e.Time.ToString("yyyy-MM-dd HH:mm:ss") +
                    " | Central time: " + eventTimeCentral.ToString("yyyy-MM-dd HH:mm:ss") +
                    " CT | " + price);
        }

        private void StartBarsRequest(Instrument instrument)
        {
            string name = KeyFor(instrument.FullName);

            Print("BARS REQUEST | submitting 2-minute history request for " + name + ".");

            BarsRequest request = new BarsRequest(
                instrument, DateTime.Now.AddDays(-15), DateTime.Now);

            request.BarsPeriod = new BarsPeriod
            {
                BarsPeriodType = BarsPeriodType.Minute,
                Value = 2
            };

            request.TradingHours = TradingHours.Get("Default 24 x 7");
            request.Update += OnBarsUpdate;

            lock (barLock)
            {
                barRequests.Add(request);
                barReady[name] = false;
            }

            request.Request((bars, errorCode, errorMessage) =>
            {
                if (State != State.Active)
                    return;

                if (errorCode != ErrorCode.NoError)
                {
                    Print("BAR REQUEST ERROR | " + name + " | " +
                          errorCode + " | " + errorMessage);

                    PerformanceDataStore.SetStatus(
                        "Bar request error for " + name + ": " +
                        errorCode + " " + errorMessage);
                    return;
                }

                int count = bars.Bars.Count;

                Print("BARS REQUEST COMPLETE | " + name +
                      " | error=" + errorCode + " | bars=" + count);

                for (int i = 0; i < count - 1; i++)
                {
                    ProcessCompletedBar(
                        name,
                        bars.Bars.GetTime(i),
                        bars.Bars.GetOpen(i),
                        bars.Bars.GetHigh(i),
                        bars.Bars.GetLow(i),
                        bars.Bars.GetClose(i),
                        bars.Bars.GetVolume(i),
                        false);
                }

                lock (barLock)
                {
                    lastBarIndexes[name] = count - 1;
                    barReady[name] = true;
                }

                Print("2-MINUTE BARS READY | " + name +
                      " | Historical bars: " + count);

                PrintCurrentSession(name);
                MarkPairHistoryLoaded(name);
            });
        }

        // A separate 1-minute history request recovers the current trading-day
        // anchor when the AddOn starts after 18:01 ET. The first eligible 1-minute
        // bar's Open represents the first available trade in that minute.
        private void StartDailyAnchorBarsRequest(Instrument instrument)
        {
            string name = KeyFor(instrument.FullName);
            BarsRequest request = new BarsRequest(
                instrument, DateTime.Now.AddDays(-3), DateTime.Now);

            request.BarsPeriod = new BarsPeriod
            {
                BarsPeriodType = BarsPeriodType.Minute,
                Value = 1
            };
            request.TradingHours = TradingHours.Get("Default 24 x 7");

            lock (barLock)
                barRequests.Add(request);

            request.Request((bars, errorCode, errorMessage) =>
            {
                if (State != State.Active)
                    return;

                if (errorCode != ErrorCode.NoError || bars == null || bars.Bars == null)
                {
                    Print("DAILY ANCHOR HISTORY ERROR | " + name + " | " +
                          errorCode + " | " + errorMessage +
                          " | Will wait for the next 18:00 ET reset if no live anchor exists.");
                    return;
                }

                DateTime nowCentral = ToCentralTime(DateTime.Now);
                DateTime targetTradingDay = GetDailyAnchorStart(nowCentral);
                if (targetTradingDay == DateTime.MinValue)
                {
                    Print("DAILY ANCHOR HISTORY | " + name +
                          " | Current time is inside reset/warm-up or maintenance window; " +
                          "live capture will arm at the next reset.");
                    return;
                }

                int count = bars.Bars.Count;
                bool restored = false;

                // Bars are chronological. The first completed 1-minute bar whose
                // timestamp is beyond the warm-up boundary is the anchor bar.
                for (int i = 0; i < count - 1; i++)
                {
                    DateTime barTime = ToCentralTime(bars.Bars.GetTime(i));
                    // NinjaTrader minute-bar timestamps represent the bar end.
                    // The bar ending at 17:02 CT opens at 17:01 CT, after warm-up.
                    DateTime firstEligibleBarEnd = targetTradingDay.AddMinutes(
                        DailyAnchorWarmupMinutes + 1);
                    if (barTime < firstEligibleBarEnd ||
                        GetDailyAnchorStart(barTime) != targetTradingDay)
                        continue;

                    double anchorOpen = bars.Bars.GetOpen(i);
                    double finalAnchor;
                    string finalSource;
                    lock (pairsLock)
                    {
                        DateTime existingStart;
                        if (!pairDailyAnchorStarts.TryGetValue(name, out existingStart) ||
                            existingStart != targetTradingDay)
                        {
                            pairDailyAnchorStarts[name] = targetTradingDay;
                            pairDailyAnchors[name] = anchorOpen;
                            pairDailyAnchorSources[name] = "1M HISTORY OPEN";
                        }
                        finalAnchor = pairDailyAnchors[name];
                        finalSource = pairDailyAnchorSources.ContainsKey(name)
                            ? pairDailyAnchorSources[name] : "UNKNOWN";
                        restored = true;
                    }

                    if (restored)
                    {
                        Print("DAILY ANCHOR HISTORY READY | " + name +
                              " | Trading day: " + targetTradingDay.ToString("yyyy-MM-dd HH:mm") +
                              " CT | Anchor: " + finalAnchor.ToString("F2", System.Globalization.CultureInfo.InvariantCulture) +
                              " | Source: " + finalSource +
                              " | Historical 1-minute anchor candidate: " + anchorOpen.ToString("F2", System.Globalization.CultureInfo.InvariantCulture) +
                              " | Bar time: " + barTime.ToString("yyyy-MM-dd HH:mm:ss") + " CT");
                    }
                    break;
                }

                if (!restored)
                    Print("DAILY ANCHOR HISTORY NOT FOUND | " + name +
                          " | Trading day: " + targetTradingDay.ToString("yyyy-MM-dd HH:mm") +
                          " CT | Leaderboard remains blocked until a valid anchor is available.");
            });
        }

        // Keep the working live BarsRequest callback implementation.
        private void OnBarsUpdate(object sender, BarsUpdateEventArgs e)
        {
            if (e.BarsSeries == null)
            {
                Print("BARS UPDATE DIAGNOSTIC | BarsSeries was null.");
                return;
            }

            if (e.BarsSeries.Instrument == null)
            {
                Print("BARS UPDATE DIAGNOSTIC | BarsSeries.Instrument was null.");
                return;
            }

            string name = KeyFor(e.BarsSeries.Instrument.FullName);

            int callbackCount;
            int lastIndex;
            bool ready;

            lock (barLock)
            {
                barsUpdateCallbackCounts.TryGetValue(name, out callbackCount);
                callbackCount++;
                barsUpdateCallbackCounts[name] = callbackCount;

                ready = barReady.TryGetValue(name, out bool r) && r;

                if (!lastBarIndexes.TryGetValue(name, out lastIndex))
                    lastIndex = -1;
            }

            if (callbackCount <= 5)
            {
                Print("BARS UPDATE RECEIVED | " + name +
                    " | senderType=" +
                    (sender == null ? "null" : sender.GetType().FullName) +
                    " | callback=" + callbackCount +
                    " | maxIndex=" + e.MaxIndex +
                    " | lastIndex=" + lastIndex +
                    " | ready=" + ready +
                    " | seriesCount=" + e.BarsSeries.Count);
            }

            if (!ready || lastIndex < 0)
            {
                if (callbackCount <= 5)
                    Print("BARS UPDATE NOT PROCESSED | " + name +
                        " | historical request not armed yet.");

                return;
            }

            int processed = 0;

            // Process completed bars only; e.MaxIndex is the forming bar.
            for (int i = Math.Max(0, lastIndex); i < e.MaxIndex; i++)
            {
                ProcessCompletedBar(
                    name,
                    e.BarsSeries.GetTime(i),
                    e.BarsSeries.GetOpen(i),
                    e.BarsSeries.GetHigh(i),
                    e.BarsSeries.GetLow(i),
                    e.BarsSeries.GetClose(i),
                    e.BarsSeries.GetVolume(i),
                    true);

                processed++;

                Print("LIVE BAR PROCESSED | " + name +
                    " | index=" + i +
                    " | barTime=" +
                    e.BarsSeries.GetTime(i).ToString("yyyy-MM-dd HH:mm:ss"));
            }

            lock (barLock)
            {
                if (lastBarIndexes.ContainsKey(name))
                    lastBarIndexes[name] =
                        Math.Max(lastBarIndexes[name], e.MaxIndex);
            }

            if (processed == 0 && callbackCount <= 5)
            {
                Print("BARS UPDATE RECEIVED BUT NO COMPLETED BAR | " + name +
                    " | maxIndex=" + e.MaxIndex +
                    " | lastIndex=" + lastIndex);
            }
        }

        private DateTime ToCentralTime(DateTime barTime)
        {
            DateTime localTime = DateTime.SpecifyKind(
                barTime, DateTimeKind.Local);

            return TimeZoneInfo.ConvertTime(localTime, centralTimeZone);
        }

        private bool TryGetSession(
            DateTime time,
            out string sessionName,
            out DateTime start,
            out DateTime end)
        {
            TimeSpan t = time.TimeOfDay;

            sessionName = null;
            start = DateTime.MinValue;
            end = DateTime.MinValue;

            if (t > new TimeSpan(17, 0, 0) || t <= new TimeSpan(3, 0, 0))
            {
                sessionName = "Asia";

                if (t > new TimeSpan(17, 0, 0))
                {
                    start = time.Date.AddHours(17);
                    end = time.Date.AddDays(1).AddHours(3);
                }
                else
                {
                    start = time.Date.AddDays(-1).AddHours(17);
                    end = time.Date.AddHours(3);
                }

                return true;
            }

            if (t > new TimeSpan(3, 0, 0) && t <= new TimeSpan(7, 30, 0))
            {
                sessionName = "London";
                start = time.Date.AddHours(3);
                end = time.Date.AddHours(7).AddMinutes(30);
                return true;
            }

            if (t > new TimeSpan(7, 30, 0) && t <= new TimeSpan(16, 0, 0))
            {
                sessionName = "US";
                start = time.Date.AddHours(7).AddMinutes(30);
                end = time.Date.AddHours(16);
                return true;
            }

            return false;
        }

        private void ProcessCompletedBar(
            string instrumentName,
            DateTime rawTime,
            double open,
            double high,
            double low,
            double close,
            long volume,
            bool logEvents)
        {
            DateTime time = ToCentralTime(rawTime);

            if (EnablePairsReturn)
                UpdatePairsReturn(instrumentName, time, open, close, logEvents, false);

            lock (sessionLock)
            {
                CloseExpiredSessions(instrumentName, time, logEvents);

                if (previousProcessedCloses.TryGetValue(
                    instrumentName, out double previousClose) && logEvents)
                {
                    DetectSessionLevelEvents(
                        instrumentName, time, previousClose, close, high, low);
                }

                previousProcessedCloses[instrumentName] = close;

                if (!TryGetSession(
                    time, out string sessionName, out DateTime start, out DateTime end))
                    return;

                string key = instrumentName + "|" + sessionName;

                if (!activeSessions.TryGetValue(key, out SessionState state) ||
                    state.StartTime != start)
                {
                    if (state != null)
                        FinalizeSession(key, state, logEvents);

                    state = new SessionState
                    {
                        InstrumentName = instrumentName,
                        SessionName = sessionName,
                        StartTime = start,
                        EndTime = end,
                        LastBarTime = time,
                        Open = open,
                        High = high,
                        Low = low,
                        Close = close,
                        Volume = volume
                    };

                    activeSessions[key] = state;

                    if (logEvents)
                    {
                        Print("SESSION START | " + instrumentName + " | " +
                              sessionName + " | " +
                              start.ToString("yyyy-MM-dd HH:mm"));
                    }
                }
                else
                {
                    state.AddBar(time, open, high, low, close, volume);
                }
            }
        }

        // =========================================================
        // PAIRS RETURN ENGINE
        // =========================================================
        private DateTime GetDailyAnchorStart(DateTime time)
        {
            // Trading day resets at 17:00 CT (18:00 ET). Do not make the new
            // anchor eligible until the one-minute warm-up has elapsed.
            DateTime candidate;

            if (time.TimeOfDay >= new TimeSpan(17, 0, 0))
                candidate = time.Date.AddHours(17);
            else if (time.TimeOfDay <= new TimeSpan(16, 0, 0))
                candidate = time.Date.AddDays(-1).AddHours(17);
            else
                return DateTime.MinValue; // Daily maintenance break: 16:00-17:00 CT.

            if (time < candidate.AddMinutes(DailyAnchorWarmupMinutes))
                return DateTime.MinValue;

            return candidate;
        }

        private bool DailyAnchorsAreSynchronized(DateTime reportTime)
        {
            DateTime expectedStart = GetDailyAnchorStart(reportTime);

            if (expectedStart == DateTime.MinValue)
                return false;

            foreach (string name in contractNames)
            {
                DateTime anchorStart;
                DateTime latestTime;

                if (!pairDailyAnchorStarts.TryGetValue(name, out anchorStart) ||
                    anchorStart != expectedStart ||
                    !pairDailyAnchors.ContainsKey(name) ||
                    !pairLivePrices.ContainsKey(name) ||
                    !pairLiveTimes.TryGetValue(name, out latestTime))
                    return false;

                if (latestTime < expectedStart.AddMinutes(DailyAnchorWarmupMinutes))
                    return false;

                if (Math.Abs((reportTime - latestTime).TotalMinutes) > PairMaxBarSkewMinutes)
                    return false;
            }

            DateTime minLatest = contractNames.Min(name => pairLiveTimes[name]);
            DateTime maxLatest = contractNames.Max(name => pairLiveTimes[name]);
            return (maxLatest - minLatest).TotalMinutes <= PairMaxBarSkewMinutes;
        }

        private void PrintDailyAnchorSyncStatus(DateTime expectedStart)
        {
            DateTime latestLiveTime = contractNames
                .Where(name => pairLiveTimes.ContainsKey(name))
                .Select(name => pairLiveTimes[name])
                .DefaultIfEmpty(DateTime.MinValue)
                .Max();

            if (lastDailyAnchorSyncLog == expectedStart ||
                latestLiveTime == DateTime.MinValue ||
                !DailyAnchorsAreSynchronized(latestLiveTime))
                return;

            lastDailyAnchorSyncLog = expectedStart;
            dailyAnchorWarmupBlockLogged.RemoveWhere(key => key.StartsWith(
                expectedStart.ToString("yyyyMMdd") + "|", StringComparison.Ordinal));

            Print("DAILY ANCHORS SYNCHRONIZED | " +
                  expectedStart.ToString("yyyy-MM-dd HH:mm") +
                  " CT | 6:00 PM ET | Warm-up: " +
                  DailyAnchorWarmupMinutes + " minute(s) | Sources: live Last or 1-minute history recovery");

            foreach (string name in contractNames)
            {
                double anchor = pairDailyAnchors[name];
                double latest = pairLivePrices[name];
                double quantity = GetQuantity(name);
                double multiplier = GetMultiplier(name);
                double pnl = (latest - anchor) * quantity * multiplier;

                Print("DAILY ANCHOR VERIFIED | " + name +
                      " | Anchor: " + anchor.ToString("F2", System.Globalization.CultureInfo.InvariantCulture) +
                      " | Current Last: " + latest.ToString("F2", System.Globalization.CultureInfo.InvariantCulture) +
                      " | Qty: " + quantity.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) +
                      " | $/point: " + multiplier.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) +
                      " | Daily P&L: " + pnl.ToString("C2", System.Globalization.CultureInfo.GetCultureInfo("en-US")) +
                      " | Anchor source: " + (pairDailyAnchorSources.ContainsKey(name) ? pairDailyAnchorSources[name] : "UNKNOWN") +
                      " | Last trade: " + pairLiveTimes[name].ToString("yyyy-MM-dd HH:mm:ss") + " CT");

                if (pairLatestCloses.ContainsKey(name) && pairLatestTimes.ContainsKey(name))
                {
                    double barClose = pairLatestCloses[name];
                    double delta = latest - barClose;
                    double ageMinutes = Math.Abs((pairLiveTimes[name] - pairLatestTimes[name]).TotalMinutes);
                    string freshness = ageMinutes <= PairMaxBarSkewMinutes ? "FRESH" : "STALE";
                    Print("LIVE VS BAR | " + name +
                          " | Last: " + latest.ToString("F2", System.Globalization.CultureInfo.InvariantCulture) +
                          " | 2m close: " + barClose.ToString("F2", System.Globalization.CultureInfo.InvariantCulture) +
                          " | Delta: " + delta.ToString("F2", System.Globalization.CultureInfo.InvariantCulture) +
                          " | Bar time: " + pairLatestTimes[name].ToString("yyyy-MM-dd HH:mm:ss") +
                          " CT | Bar status: " + freshness);
                }
                else
                {
                    Print("LIVE VS BAR | " + name + " | 2-minute bar close unavailable yet.");
                }
            }
        }

        private DateTime GetWeeklyAnchorStart(DateTime time)
        {
            int daysSinceSunday = (int)time.DayOfWeek;

            DateTime candidate = time.Date
                .AddDays(-daysSinceSunday)
                .AddHours(17);

            if (time <= candidate)
                candidate = candidate.AddDays(-7);

            return candidate;
        }

        private double GetMultiplier(string name)
        {
            if (name.StartsWith("MNQ")) return MultMNQ;
            if (name.StartsWith("MES")) return MultMES;
            if (name.StartsWith("MGC")) return MultMGC;
            if (name.StartsWith("MCL")) return MultMCL;
            

            return 1.0;
        }

        private double GetQuantity(string name)
        {
            if (name.StartsWith("MNQ")) return QtyMNQ;
            if (name.StartsWith("MES")) return QtyMES;
            if (name.StartsWith("MGC")) return QtyMGC;
            if (name.StartsWith("MCL")) return QtyMCL;
            //if (name.StartsWith("MBT")) return QtyMBT;

            return 1.0;
        }

        private static bool IsCorrelatedPair(string a, string b)
        {
            string rootA = a.Split(' ')[0];
            string rootB = b.Split(' ')[0];
            return CorrelatedRoots.Contains(rootA) && CorrelatedRoots.Contains(rootB);
        }

        private void UpdatePairsReturn(
            string instrumentName,
            DateTime time,
            double barOpen,
            double close,
            bool logEvents,
            bool isLiveTick)
        {
            lock (pairsLock)
            {
                if (!isLiveTick)
                {
                    // Historical/realtime completed bars are used only for the
                    // performance-history store. They never set the live anchor.
                    DateTime historyDailyStart = GetDailyAnchorStart(time);
                    if (historyDailyStart != DateTime.MinValue &&
                        (!pairHistoryDayAnchorStarts.TryGetValue(instrumentName, out DateTime oldHistoryStart) ||
                         oldHistoryStart != historyDailyStart))
                    {
                        pairHistoryDayAnchorStarts[instrumentName] = historyDailyStart;
                        pairHistoryDayAnchors[instrumentName] = barOpen;
                    }

                    DateTime weeklyStart = GetWeeklyAnchorStart(time);
                    if (time.TimeOfDay > new TimeSpan(17, 0, 0) ||
                        time.TimeOfDay <= new TimeSpan(16, 0, 0))
                    {
                        if (!pairWeeklyAnchorStarts.TryGetValue(
                            instrumentName, out DateTime existingWeekly) ||
                            existingWeekly != weeklyStart)
                        {
                            pairWeeklyAnchorStarts[instrumentName] = weeklyStart;
                            pairWeeklyAnchors[instrumentName] = barOpen;
                        }
                    }

                    pairLatestCloses[instrumentName] = close;
                    pairLatestTimes[instrumentName] = time;

                    double historyScale = GetMultiplier(instrumentName) * GetQuantity(instrumentName);
                    if (pairHistoryDayAnchors.TryGetValue(instrumentName, out double historicalDayAnchor))
                        GetHistory(pairHistoryDayPnl, instrumentName)[time] =
                            (close - historicalDayAnchor) * historyScale;

                    if (pairWeeklyAnchors.TryGetValue(instrumentName, out double historicalWeekAnchor))
                        GetHistory(pairHistoryWeekPnl, instrumentName)[time] =
                            (close - historicalWeekAnchor) * historyScale;

                    return;
                }

                // Every Last event updates the live mark. During 17:00-17:01 CT
                // prices are observed, but the new trading-day anchor is not armed.
                pairLivePrices[instrumentName] = close;
                pairLiveTimes[instrumentName] = time;

                DateTime tradingDay = GetTradingDayStart(time);
                DateTime warmupEnd = tradingDay.AddMinutes(Math.Max(DailyAnchorWarmupMinutes, 1));

                // Observe the reset/warm-up minute independently for each contract.
                if (time >= tradingDay && time < warmupEnd)
                    dailyAnchorWarmupObserved[instrumentName] = tradingDay;

                DateTime dailyStart = GetDailyAnchorStart(time);
                if (dailyStart == DateTime.MinValue)
                    return;

                if (!pairDailyAnchorStarts.TryGetValue(
                    instrumentName, out DateTime existingDaily) ||
                    existingDaily != dailyStart)
                {
                    DateTime observedWarmup;
                    if (!dailyAnchorWarmupObserved.TryGetValue(instrumentName, out observedWarmup) ||
                        observedWarmup != dailyStart)
                    {
                        string blockedKey = instrumentName + "|" + dailyStart.ToString("yyyyMMdd");
                        if (dailyAnchorWarmupBlockLogged.Add(blockedKey))
                            Print("DAILY ANCHOR NOT CAPTURED | " + instrumentName +
                                  " | Trading day: " + dailyStart.ToString("yyyy-MM-dd HH:mm") +
                                  " CT | AddOn did not observe the 17:00-17:01 CT warm-up and no 1-minute historical anchor is loaded yet. " +
                                  "Waiting for history or the next reset; startup price will NOT be used as anchor.");
                        return;
                    }

                    // First actual Last trade at or after 17:01 CT (18:01 ET).
                    pairDailyAnchorStarts[instrumentName] = dailyStart;
                    pairDailyAnchors[instrumentName] = close;
                    pairDailyAnchorSources[instrumentName] = "LIVE LAST";

                    Print("DAILY ANCHOR CAPTURED | " + instrumentName +
                          " | Trading day: " + dailyStart.ToString("yyyy-MM-dd HH:mm") +
                          " CT | Warm-up: " + DailyAnchorWarmupMinutes +
                          "m | First eligible LIVE LAST: " + close.ToString(
                              "F2", System.Globalization.CultureInfo.InvariantCulture) +
                          " | Trade time: " + time.ToString("yyyy-MM-dd HH:mm:ss") + " CT");
                }

                PrintDailyAnchorSyncStatus(dailyStart);

                // Do not calculate anything until every instrument has an anchor
                // for this same trading day and sufficiently fresh Last data.
                if (!DailyAnchorsAreSynchronized(time))
                {
                    List<string> waiting = new List<string>();
                    foreach (string contract in contractNames)
                    {
                        DateTime anchorDay;
                        DateTime lastTime;
                        if (!pairDailyAnchorStarts.TryGetValue(contract, out anchorDay) || anchorDay != dailyStart)
                            waiting.Add(contract + " anchor");
                        else if (!pairLiveTimes.TryGetValue(contract, out lastTime) ||
                                 Math.Abs((time - lastTime).TotalMinutes) > PairMaxBarSkewMinutes)
                            waiting.Add(contract + " fresh Last");
                    }

                    string blockedStatus = waiting.Count > 0
                        ? string.Join(", ", waiting)
                        : "Last timestamps exceed the " + PairMaxBarSkewMinutes + "-minute synchronization window";
                    string blockedKey = dailyStart.ToString("yyyyMMdd") + "|" + blockedStatus;
                    if (dailyAnchorWarmupBlockLogged.Add(blockedKey))
                        Print("DAILY LEADERBOARD | BLOCKED | " + blockedStatus);
                    return;
                }

                DateTime reportTime = contractNames.Max(name => pairLiveTimes[name]);

                if (reportTime <= lastPairsReportTime)
                    return;

                Dictionary<string, double> weekPnl = CurrentPnl(pairWeeklyAnchors);
                Dictionary<string, double> dayPnl = CurrentPnl(pairDailyAnchors);

                Dictionary<string, double> weekLegs;
                Dictionary<string, double> weekSpreads;
                Dictionary<string, double> dayLegs;
                Dictionary<string, double> daySpreads;

                BuildPerformanceMaps(weekPnl, out weekLegs, out weekSpreads);
                BuildPerformanceMaps(dayPnl, out dayLegs, out daySpreads);

                if (dayLegs == null)
                    return;

                PerformanceDataStore.Publish(
                    reportTime, weekLegs, weekSpreads, dayLegs, daySpreads);

                Dictionary<string, double> pnl = dayPnl;
                if (pnl == null)
                    return;

                string modeLabel = "DAILY";

                // One ranking source for all strategy types. Pair entries include
                // same-direction (L/L or S/S) and mixed-direction (L/S or S/L)
                // combinations, all ranked by combined dollar return.
                // MNQ and MES are never combined.
                List<RankEntry> ranking = BuildEntries(pnl);

                // ---- One high of day across trios, pairs, singles ----
                // Every row's own peak is tracked first (before any filters),
                // so the "own" drawdown works for all rows.
                bool newHighOfDay = false;

                foreach (RankEntry e in ranking)
                {
                    UpdateLabelPeak(e.Label, Math.Abs(e.Value), reportTime);

                    if (e.Kind == "TRIO" && !HighOfDayIncludesTrios) continue;
                    if (e.Kind == "SINGLE" && !HighOfDayIncludesSingles) continue;

                    if (UpdateHighOfDay(e.Label, Math.Abs(e.Value), reportTime))
                        newHighOfDay = true;
                }

                string leaderboardHeader =
                    "LEADERBOARD | " + reportTime.ToString("yyyy-MM-dd HH:mm") + " CT";

                string highOfDayDisplayLabel = highOfDayPair == null ? null :
                    FormatLeaderboardLabel(
                        highOfDayPair,
                        highOfDayPair.Count(c => c == '/') == 2 ? "TRIO" : "");

                string highOfDayKind = highOfDayPair == null ? "" :
                    (highOfDayPair.Count(c => c == '/') == 2 ? "TRIO" :
                     highOfDayPair.Count(c => c == '/') == 1 ? "PAIR" : "SINGLE");

                string highOfDayLine = highOfDayPair == null ? null :
                    GetDirectionalIndicator(highOfDayPair, highOfDayKind) + " HIGH OF DAY | " +
                    highOfDayDisplayLabel + " | " +
                    FormatDollar(highOfDayValue) + " | " +
                    highOfDayTime.ToString("yyyy-MM-dd HH:mm") + " CT";

                // Each category is independently sorted and ranked. The $100
                // threshold affects display only; all entries above were already
                // included in peak and high-of-day tracking.
                List<string> leaderboardRows = new List<string>();

                AppendLeaderboardSection(
                    leaderboardRows, "TRIO",
                    ranking.Where(e => e.Kind == "TRIO"));

                AppendLeaderboardSection(
                    leaderboardRows, "PAIR",
                    ranking.Where(e => e.Kind == "PAIR"));

                AppendLeaderboardSection(
                    leaderboardRows, "SINGLE",
                    ranking.Where(e => e.Kind == "SINGLE"));

                // A new high of day forces a print/alert only if the HOD cooldown has elapsed.
                // HOD tracking itself still updates on every tick.
                bool hodTriggerDue =
                    newHighOfDay &&
                    (lastHodTriggerTime == DateTime.MinValue ||
                     (reportTime - lastHodTriggerTime).TotalMinutes >= HodCooldownMinutes);

                if (hodTriggerDue ||
                    lastLeaderboardPrintTime == DateTime.MinValue ||
                    (reportTime - lastLeaderboardPrintTime).TotalSeconds >= LeaderboardPrintSeconds)
                {
                    Print(leaderboardHeader);
                    if (highOfDayLine != null) Print(highOfDayLine);
                    foreach (string row in leaderboardRows) Print(row);
                    lastLeaderboardPrintTime = reportTime;
                }

                lastPairsReportTime = reportTime;

                // Labels already carry direction, so a flip counts as a leader change.
                string currentLeaderKey = ranking.Count > 0 ? ranking[0].Label : null;

                bool overallLeaderChanged =
                    lastLeaderboardLeaderKey != null &&
                    currentLeaderKey != null &&
                    !string.Equals(currentLeaderKey, lastLeaderboardLeaderKey, StringComparison.Ordinal);

                bool leaderboardIntervalElapsed =
                    lastLeaderboardAlertTime == DateTime.MinValue ||
                    (reportTime - lastLeaderboardAlertTime).TotalMinutes >= LeaderboardAlertIntervalMinutes;

                bool leaderChangeDue =
                    overallLeaderChanged &&
                    (lastLeaderboardAlertTime == DateTime.MinValue ||
                     (reportTime - lastLeaderboardAlertTime).TotalMinutes >= LeaderChangeMinGapMinutes);

                bool leaderboardAlertSent = false;

                if (leaderboardIntervalElapsed || leaderChangeDue || hodTriggerDue)
                {
                    string leaderboardMessage =
                        leaderboardHeader + "\n\n" +
                        (highOfDayLine != null ? highOfDayLine + "\n\n" : "") +
                        string.Join("\n", leaderboardRows);

                    string leaderboardKey = hodTriggerDue
                        ? "LEADERBOARD|HOD|" + modeLabel
                        : "LEADERBOARD|" + modeLabel;

                    Notify(leaderboardKey, leaderboardMessage, 0, false);
                    lastLeaderboardAlertTime = reportTime;
                    if (hodTriggerDue) lastHodTriggerTime = reportTime;
                    leaderboardAlertSent = true;
                }

                // Only move the announced-leader marker when an alert actually went out
                // (or on the first reading), so a suppressed flip isn't silently forgotten.
                if (leaderboardAlertSent || lastLeaderboardLeaderKey == null)
                    lastLeaderboardLeaderKey = currentLeaderKey;

                RankEntry topPair = ranking
                    .Where(e => e.Kind == "PAIR")
                    .OrderByDescending(e => e.Value)
                    .FirstOrDefault();

                if (AlertPairLeaderChange && topPair != null)
                    CheckLeaderChange(topPair, modeLabel);
            }
        }

        // =========================================================
        // LEADERBOARD DISPLAY HELPERS
        // =========================================================
        private class RankEntry
        {
            public string Label;
            public double Value;   // always shown from the winning side
            public string Kind;    // "TRIO", "PAIR", "SINGLE"
        }

        // "MNQ/MCL" with signed spread -> "L MCL / S MNQ" (winning side first).
        private static string WinningLabel(string name, double signed)
        {
            if (name.IndexOf('/') >= 0)
            {
                string[] p = name.Split('/');
                return signed >= 0
                    ? "L " + p[0] + " / S " + p[1]
                    : "L " + p[1] + " / S " + p[0];
            }

            return (signed >= 0 ? "L " : "S ") + name;
        }

        // Preferred display order for trio (and pair) legs:
        // MNQ or MES first, then MGC, then MCL, then MBT.
        private static int TrioOrderKey(string shortName)
        {
            if (shortName.Equals("MNQ", StringComparison.OrdinalIgnoreCase) ||
                shortName.Equals("MES", StringComparison.OrdinalIgnoreCase))
                return 0;
            if (shortName.Equals("MGC", StringComparison.OrdinalIgnoreCase))
                return 1;
            if (shortName.Equals("MCL", StringComparison.OrdinalIgnoreCase))
                return 2;
            if (shortName.Equals("MBT", StringComparison.OrdinalIgnoreCase))
                return 3;
            return 9;
        }

        private static string[] OrderLegs(string x, string y, string z)
        {
            string[] legs = { x, y, z };
            Array.Sort(legs, (a, b) => TrioOrderKey(a).CompareTo(TrioOrderKey(b)));
            return legs;
        }

        // Builds a trio label with names in preferred order and the given long/short signs.
        // signs[i] == true means Long for orderedLegs[i].
        private static string MakeTrioLabel(string[] orderedLegs, bool[] longs)
        {
            return string.Format("{0} {1} / {2} {3} / {4} {5}",
                longs[0] ? "L" : "S", orderedLegs[0],
                longs[1] ? "L" : "S", orderedLegs[1],
                longs[2] ? "L" : "S", orderedLegs[2]);
        }

        // One merged list: trios + pairs + singles, ranked by dollars.
        // MNQ and MES are never combined in any pair or trio.
        private List<RankEntry> BuildEntries(Dictionary<string, double> pnl)
        {
            List<RankEntry> entries = new List<RankEntry>();

            // ---- Singles (always included) ----
            foreach (string name in contractNames)
            {
                if (!pnl.ContainsKey(name)) continue;
                entries.Add(new RankEntry
                {
                    Label = WinningLabel(ShortName(name), pnl[name]),
                    Value = Math.Abs(pnl[name]),
                    Kind = "SINGLE"
                });
            }

            // ---- Pairs (skip any MNQ↔MES combination) ----
            for (int i = 0; i < contractNames.Length; i++)
            {
                for (int j = i + 1; j < contractNames.Length; j++)
                {
                    string a = contractNames[i];
                    string b = contractNames[j];
                    if (IsCorrelatedPair(a, b)) continue;

                    if (!pnl.ContainsKey(a) || !pnl.ContainsKey(b)) continue;

                    AddDirectionalPairEntries(entries,
                        ShortName(a), ShortName(b),
                        pnl[a], pnl[b]);
                }
            }

            // ---- Trios (skip any trio that contains both MNQ and MES) ----
            // Labels always show instrument names in preferred order:
            //   (MNQ|MES) → MGC → MCL → MBT
            // Example: "L MNQ / S MGC / S MCL"
            if (EnableTrioReturn)
            {
                List<RankEntry> allTrios = new List<RankEntry>();

                for (int i = 0; i < contractNames.Length; i++)
                {
                    for (int j = i + 1; j < contractNames.Length; j++)
                    {
                        for (int k = j + 1; k < contractNames.Length; k++)
                        {
                            string a = contractNames[i];
                            string b = contractNames[j];
                            string c = contractNames[k];

                            // Exclude any trio that contains both correlated roots
                            bool hasMnq = a.StartsWith("MNQ", StringComparison.OrdinalIgnoreCase) ||
                                          b.StartsWith("MNQ", StringComparison.OrdinalIgnoreCase) ||
                                          c.StartsWith("MNQ", StringComparison.OrdinalIgnoreCase);
                            bool hasMes = a.StartsWith("MES", StringComparison.OrdinalIgnoreCase) ||
                                          b.StartsWith("MES", StringComparison.OrdinalIgnoreCase) ||
                                          c.StartsWith("MES", StringComparison.OrdinalIgnoreCase);
                            if (hasMnq && hasMes) continue;

                            if (!pnl.ContainsKey(a) || !pnl.ContainsKey(b) || !pnl.ContainsKey(c))
                                continue;

                            string sa = ShortName(a);
                            string sb = ShortName(b);
                            string sc = ShortName(c);

                            // Order the three legs for consistent display.
                            string[] ordered = OrderLegs(sa, sb, sc);

                            // Map each ordered short-name back to its P&L so we can
                            // evaluate the four directional structures correctly.
                            double pa = pnl[a], pb = pnl[b], pc = pnl[c];
                            double p0 = ordered[0] == sa ? pa : (ordered[0] == sb ? pb : pc);
                            double p1 = ordered[1] == sa ? pa : (ordered[1] == sb ? pb : pc);
                            double p2 = ordered[2] == sa ? pa : (ordered[2] == sb ? pb : pc);

                            // Four unique direction combinations (relative to the ordered legs).
                            // Index 0 = L/L/L, 1 = L/L/S, 2 = L/S/L, 3 = L/S/S
                            double[] raw = {
                                p0 + p1 + p2,
                                p0 + p1 - p2,
                                p0 - p1 + p2,
                                p0 - p1 - p2
                            };

                            bool[][] longPatterns = {
                                new[] { true,  true,  true  },
                                new[] { true,  true,  false },
                                new[] { true,  false, true  },
                                new[] { true,  false, false }
                            };

                            for (int t = 0; t < raw.Length; t++)
                            {
                                bool flipped = TrioFlipToWinningSide && raw[t] < 0;
                                double v = TrioFlipToWinningSide ? Math.Abs(raw[t]) : raw[t];

                                if (TrioOnlyAboveZero && v <= 0)
                                    continue;

                                bool[] longs = longPatterns[t];
                                if (flipped)
                                {
                                    // Invert every leg when we flip to the winning side.
                                    longs = new[] { !longs[0], !longs[1], !longs[2] };
                                }

                                allTrios.Add(new RankEntry
                                {
                                    Label = MakeTrioLabel(ordered, longs),
                                    Value = v,
                                    Kind = "TRIO"
                                });
                            }
                        }
                    }
                }

                // Keep only the strongest trios overall so the leaderboard stays readable.
                entries.AddRange(allTrios
                    .OrderByDescending(t => t.Value)
                    .Take(Math.Max(8, TrioShowTopN * 2)));
            }

            return entries.OrderByDescending(x => x.Value).ToList();
        }

        // Adds the two unique pair structures for a symbol pair. Inverting both
        // legs produces the same return with the opposite sign, so each structure
        // is flipped as a unit and represented once by its positive winning return.
        // Legs are always shown in preferred order: (MNQ|MES) → MGC → MCL → MBT.
        private static void AddDirectionalPairEntries(
            List<RankEntry> entries,
            string firstName,
            string secondName,
            double firstLongPnl,
            double secondLongPnl)
        {
            // Order the two legs for consistent display.
            bool firstIsEarlier = TrioOrderKey(firstName) <= TrioOrderKey(secondName);
            string leftName  = firstIsEarlier ? firstName  : secondName;
            string rightName = firstIsEarlier ? secondName : firstName;
            double leftPnl   = firstIsEarlier ? firstLongPnl  : secondLongPnl;
            double rightPnl  = firstIsEarlier ? secondLongPnl : firstLongPnl;

            // Same-direction structure (L/L or S/S)
            double sameDirection = leftPnl + rightPnl;
            bool sameFlipped = sameDirection < 0;

            entries.Add(new RankEntry
            {
                Label = sameFlipped
                    ? "S " + leftName + " / S " + rightName
                    : "L " + leftName + " / L " + rightName,
                Value = Math.Abs(sameDirection),
                Kind = "PAIR"
            });

            // Mixed-direction structure (L/S or S/L)
            // Relative to the ordered legs: left long / right short
            double mixedDirection = leftPnl - rightPnl;
            bool mixedFlipped = mixedDirection < 0;

            entries.Add(new RankEntry
            {
                Label = mixedFlipped
                    ? "S " + leftName + " / L " + rightName
                    : "L " + leftName + " / S " + rightName,
                Value = Math.Abs(mixedDirection),
                Kind = "PAIR"
            });
        }

        // Labels already contain the instrument names in preferred order
        // (e.g. "L MNQ / S MGC / S MCL"). Just return them as-is.
        private static string FormatLeaderboardLabel(string label, string kind)
        {
            return label ?? "";
        }

        // Discord direction markers:
        // Trio: 3L = green, 2L/1S = light green, 1L/2S = light red, 3S = red.
        // Pair: L/L = green, mixed direction = yellow, S/S = red.
        // Single: green for long, red for short.
        private static string GetDirectionalIndicator(string label, string kind)
        {
            if (string.IsNullOrEmpty(label))
                return "";

            if (string.Equals(kind, "TRIO", StringComparison.Ordinal))
            {
                string[] legs = label.Split('/');
                int longCount = 0;

                foreach (string leg in legs)
                {
                    if (leg.Trim().StartsWith("L ", StringComparison.Ordinal))
                        longCount++;
                }

                if (longCount == 3) return "⬆";
                if (longCount == 2) return "➜";
                if (longCount == 1) return "⬅";
                if (longCount == 0) return "⬇";
                return " ";
            }

            if (string.Equals(kind, "PAIR", StringComparison.Ordinal))
            {
                string[] legs = label.Split('/');
                int longCount = 0;

                foreach (string leg in legs)
                {
                    if (leg.Trim().StartsWith("L ", StringComparison.Ordinal))
                        longCount++;
                }

                if (longCount == 2) return "⬆";
                if (longCount == 0) return "⬇";
                return " ";
            }

            return label.TrimStart().StartsWith("L ", StringComparison.Ordinal)
                ? " "
                : label.TrimStart().StartsWith("S ", StringComparison.Ordinal)
                    ? " "
                    : " ";
        }

        // Adds one independently ranked section. Entries below $100 remain in
        // the calculation/peak engine but are omitted from the displayed rows.
        private void AppendLeaderboardSection(
            List<string> rows,
            string sectionName,
            IEnumerable<RankEntry> sourceEntries)
        {
            List<RankEntry> qualifying = sourceEntries
                .Where(e => e.Value >= LeaderboardDisplayMinimum)
                .OrderByDescending(e => e.Value)
                .ToList();

            if (string.Equals(sectionName, "PAIR", StringComparison.Ordinal))
                qualifying = qualifying.Take(PairShowTopN).ToList();

            if (qualifying.Count == 0)
                return;

            if (rows.Count > 0)
                rows.Add("");

            rows.Add(sectionName);

            for (int i = 0; i < qualifying.Count; i++)
            {
                RankEntry e = qualifying[i];
                string displayLabel = FormatLeaderboardLabel(e.Label, e.Kind);
                string indicator = GetDirectionalIndicator(e.Label, e.Kind);
                string row = "#" + (i + 1) + " " + indicator + " " + displayLabel +
                    " | " + FormatDollar(e.Value);

                double ownPeak;
                double ownDd = labelPeaks.TryGetValue(e.Label, out ownPeak)
                    ? Math.Max(0, ownPeak - e.Value)
                    : 0;

                DateTime drawLimitTime;
                bool drawLimitBreached =
                    labelDrawLimitTimes.TryGetValue(e.Label, out drawLimitTime);

                if (drawLimitBreached)
                {
                    // Keep showing the breach time for the rest of the trading day,
                    // even if the strategy subsequently recovers.
                    row += " (-" + ownDd.ToString("#,##0",
                        System.Globalization.CultureInfo.InvariantCulture) + ")";

                    DateTime peakTime;
                    if (labelPeakTimes.TryGetValue(e.Label, out peakTime))
                        row += " peak " + peakTime.ToString("HH:mm");

                    row += " | draw limit " + drawLimitTime.ToString("HH:mm");
                }
                else
                {
                    // No $125 breach so far today: keep the concise peak marker.
                    row += " (peak)";
                }

                rows.Add(row);
            }
        }

        // Tracks each displayed strategy's intraday peak and its first $125
        // peak-to-current drawdown breach. Resets at 17:00 CT with the trading day.
        private void UpdateLabelPeak(string label, double absValue, DateTime time)
        {
            DateTime day = GetTradingDayStart(time);

            if (day != labelPeaksTradingDay)
            {
                labelPeaksTradingDay = day;
                labelPeaks.Clear();
                labelPeakTimes.Clear();
                labelDrawLimitTimes.Clear();
            }

            double existing;
            if (!labelPeaks.TryGetValue(label, out existing) || absValue > existing)
            {
                labelPeaks[label] = absValue;
                labelPeakTimes[label] = time;
            }

            // Use the updated running peak, then record only the first threshold
            // crossing. The timestamp is intentionally not cleared on recovery.
            double currentPeak = labelPeaks[label];
            double drawdownFromPeak = Math.Max(0, currentPeak - absValue);

            if (drawdownFromPeak >= DrawLimitThresholdDollars &&
                (time - day).TotalHours >= DrawLimitIgnoreHours &&
                !labelDrawLimitTimes.ContainsKey(label))
            {
                labelDrawLimitTimes[label] = time;
            }
        }

        // Tracks the largest trio / pair / single of the trading day (resets at 17:00 CT).
        // The label already carries direction (winning side), and the value is positive.
        // Returns true when a new high of day was set.
        private bool UpdateHighOfDay(string label, double absValue, DateTime time)
        {
            DateTime day = GetTradingDayStart(time);

            if (day != highOfDayTradingDay)
            {
                highOfDayTradingDay = day;
                highOfDayPair = null;
                highOfDayValue = 0;
                highOfDayTime = DateTime.MinValue;
            }

            if (highOfDayPair != null && absValue <= highOfDayValue)
                return false;

            highOfDayPair = label;
            highOfDayValue = absValue;
            highOfDayTime = time;
            return true;
        }

        private void CheckLeaderChange(RankEntry top, string modeLabel)
        {
            string leader = top.Label;

            if (lastAnnouncedLeader == null)
            {
                lastAnnouncedLeader = leader;
                lastLeaderAlertTime = DateTime.UtcNow;
                return;
            }

            if (leader == lastAnnouncedLeader)
                return;

            if ((DateTime.UtcNow - lastLeaderAlertTime).TotalMinutes <
                PairLeaderCooldownMinutes)
                return;

            string previous = lastAnnouncedLeader;

            lastAnnouncedLeader = leader;
            lastLeaderAlertTime = DateTime.UtcNow;

            Notify(
                "LEADER|" + leader,
                "**New best pair (" + modeLabel + "):** " + leader +
                " | combined return " + FormatDollar(top.Value) +
                " | was " + previous,
                0);
        }

        private void MarkPairHistoryLoaded(string instrumentName)
        {
            if (!EnablePairsReturn)
                return;

            lock (pairsLock)
            {
                pairHistoryLoaded.Add(instrumentName);

                if (!contractNames.All(n => pairHistoryLoaded.Contains(n)))
                {
                    string waitingFor = string.Join(
                        ", ",
                        contractNames.Where(n => !pairHistoryLoaded.Contains(n)));

                    Print("PERFORMANCE HISTORY | Waiting for historical bars from: " +
                          waitingFor);

                    PerformanceDataStore.SetStatus(
                        "Backfill: " + pairHistoryLoaded.Count + " of " +
                        contractNames.Length + " contracts loaded. Waiting for: " +
                        waitingFor + " | Loaded as: " +
                        string.Join(", ", pairHistoryLoaded));

                    return;
                }

                RebuildHistoricalPerformanceHistory();
            }
        }

        private void RebuildHistoricalPerformanceHistory()
        {
            List<DateTime> allTimes = pairHistoryDayPnl.Values
                .Concat(pairHistoryWeekPnl.Values)
                .SelectMany(history => history.Keys)
                .Distinct()
                .OrderBy(time => time)
                .ToList();

            SortedDictionary<DateTime, Dictionary<string, double>> weekMap =
                ReplayHistory(pairHistoryWeekPnl, allTimes);

            SortedDictionary<DateTime, Dictionary<string, double>> dayMap =
                ReplayHistory(pairHistoryDayPnl, allTimes);

            if (weekMap.Count == 0 && dayMap.Count == 0)
            {
                string counts = string.Join(", ", contractNames.Select(n =>
                    n + " " +
                    (pairHistoryWeekPnl.ContainsKey(n)
                        ? pairHistoryWeekPnl[n].Count : 0) +
                    " bars"));

                Print("PERFORMANCE HISTORY | Backfill incomplete: no synchronized snapshots. Usable bars: " +
                      counts);

                PerformanceDataStore.SetStatus(
                    "Backfill found no synchronized snapshots. Usable bars: " + counts);

                return;
            }

            PerformanceDataStore.Clear();

            int published = 0;

            foreach (DateTime stamp in weekMap.Keys.Union(dayMap.Keys).OrderBy(t => t))
            {
                Dictionary<string, double> weekPnl;
                Dictionary<string, double> dayPnl;

                Dictionary<string, double> weekLegs = null;
                Dictionary<string, double> weekSpreads = null;
                Dictionary<string, double> dayLegs = null;
                Dictionary<string, double> daySpreads = null;

                if (weekMap.TryGetValue(stamp, out weekPnl))
                    BuildPerformanceMaps(weekPnl, out weekLegs, out weekSpreads);

                if (dayMap.TryGetValue(stamp, out dayPnl))
                    BuildPerformanceMaps(dayPnl, out dayLegs, out daySpreads);

                // Seed the high of day and each label's own peak from history
                // so a mid-day restart does not start from zero.
                if (!PairUseWeeklyAnchor && dayPnl != null)
                {
                    foreach (RankEntry e in BuildEntries(dayPnl))
                    {
                        UpdateLabelPeak(e.Label, Math.Abs(e.Value), stamp);

                        if (e.Kind == "TRIO" && !HighOfDayIncludesTrios) continue;
                        if (e.Kind == "SINGLE" && !HighOfDayIncludesSingles) continue;
                        UpdateHighOfDay(e.Label, Math.Abs(e.Value), stamp);
                    }
                }

                PerformanceDataStore.Publish(
                    stamp, weekLegs, weekSpreads, dayLegs, daySpreads);

                published++;
            }

            Print("PERFORMANCE HISTORY | Backfill complete | Snapshots: " +
                  published + " | Earliest: " +
                  (allTimes.Count > 0
                      ? allTimes[0].ToString("yyyy-MM-dd HH:mm") : "n/a") +
                  " | Latest: " +
                  (allTimes.Count > 0
                      ? allTimes[allTimes.Count - 1].ToString("yyyy-MM-dd HH:mm") : "n/a"));

            PerformanceDataStore.SetStatus(
                "Backfill complete: " + published + " snapshots.");
        }

        private SortedDictionary<DateTime, Dictionary<string, double>> ReplayHistory(
            Dictionary<string, SortedDictionary<DateTime, double>> history,
            List<DateTime> allTimes)
        {
            SortedDictionary<DateTime, Dictionary<string, double>> result =
                new SortedDictionary<DateTime, Dictionary<string, double>>();

            foreach (string name in contractNames)
            {
                if (!history.ContainsKey(name) || history[name].Count == 0)
                    return result;
            }

            Dictionary<string, List<KeyValuePair<DateTime, double>>> series =
                contractNames.ToDictionary(name => name, name => history[name].ToList());

            Dictionary<string, int> indexes =
                contractNames.ToDictionary(name => name, name => 0);

            Dictionary<string, DateTime> latestTimes = new Dictionary<string, DateTime>();
            Dictionary<string, double> latestPnl = new Dictionary<string, double>();

            foreach (DateTime time in allTimes)
            {
                foreach (string name in contractNames)
                {
                    List<KeyValuePair<DateTime, double>> points = series[name];
                    int index = indexes[name];

                    while (index < points.Count && points[index].Key <= time)
                    {
                        latestTimes[name] = points[index].Key;
                        latestPnl[name] = points[index].Value;
                        index++;
                    }

                    indexes[name] = index;
                }

                if (!contractNames.All(name =>
                    latestTimes.ContainsKey(name) && latestPnl.ContainsKey(name)))
                    continue;

                DateTime minTime = contractNames.Min(name => latestTimes[name]);
                DateTime maxTime = contractNames.Max(name => latestTimes[name]);

                if ((maxTime - minTime).TotalMinutes > PairMaxBarSkewMinutes)
                    continue;

                // Daily replay must not combine a newly anchored instrument with
                // stale P&L from the prior trading day. Weekly replay is unchanged.
                if (object.ReferenceEquals(history, pairHistoryDayPnl))
                {
                    DateTime expectedDay = GetDailyAnchorStart(maxTime);
                    if (expectedDay == DateTime.MinValue ||
                        GetDailyAnchorStart(minTime) != expectedDay ||
                        contractNames.Any(name =>
                            GetDailyAnchorStart(latestTimes[name]) != expectedDay))
                        continue;
                }

                result[maxTime] = new Dictionary<string, double>(latestPnl);
            }

            return result;
        }

        private void BuildPerformanceMaps(
            Dictionary<string, double> pnl,
            out Dictionary<string, double> legPnl,
            out Dictionary<string, double> pairSpreads)
        {
            legPnl = null;
            pairSpreads = null;

            if (pnl == null)
                return;

            // Only publish the original three legs for the external PerformanceDataStore
            // so existing consumers keep working. Live ranking uses the full set.
            string[] originalThree = { "MNQ 12-26", "MGC 02-27", "MCL 01-27" };

            foreach (string name in originalThree)
            {
                if (!pnl.ContainsKey(name))
                    return;
            }

            legPnl = new Dictionary<string, double>
            {
                { "MNQ", pnl["MNQ 12-26"] },
                { "MGC", pnl["MGC 02-27"] },
                { "MCL", pnl["MCL 01-27"] }
            };

            pairSpreads = new Dictionary<string, double>
            {
                { "MNQ/MGC", pnl["MNQ 12-26"] - pnl["MGC 02-27"] },
                { "MNQ/MCL", pnl["MNQ 12-26"] - pnl["MCL 01-27"] },
                { "MGC/MCL", pnl["MGC 02-27"] - pnl["MCL 01-27"] }
            };
        }

        private Dictionary<string, double> CurrentPnl(
            Dictionary<string, double> anchors)
        {
            Dictionary<string, double> result = new Dictionary<string, double>();

            foreach (string name in contractNames)
            {
                if (!anchors.TryGetValue(name, out double anchor))
                    return null;

                double livePrice;
                if (!pairLivePrices.TryGetValue(name, out livePrice))
                    return null;

                result[name] =
                    (livePrice - anchor) *
                    GetMultiplier(name) * GetQuantity(name);
            }

            return result;
        }

        private SortedDictionary<DateTime, double> GetHistory(
            Dictionary<string, SortedDictionary<DateTime, double>> store,
            string name)
        {
            if (!store.TryGetValue(name, out SortedDictionary<DateTime, double> history))
            {
                history = new SortedDictionary<DateTime, double>();
                store[name] = history;
            }

            return history;
        }

        private void CloseExpiredSessions(
            string instrumentName,
            DateTime time,
            bool logEvents)
        {
            List<string> expiredKeys = new List<string>();

            foreach (KeyValuePair<string, SessionState> pair in activeSessions)
            {
                if (pair.Value.InstrumentName == instrumentName &&
                    time > pair.Value.EndTime)
                    expiredKeys.Add(pair.Key);
            }

            foreach (string key in expiredKeys)
            {
                SessionState state = activeSessions[key];
                FinalizeSession(key, state, logEvents);
                activeSessions.Remove(key);
            }
        }

        private void FinalizeSession(string key, SessionState state, bool logEvents)
        {
            previousSessions[key] = state;

            if (!logEvents)
                return;

            Print("SESSION COMPLETE | " + state.InstrumentName + " | " +
                  state.SessionName +
                  " | O: " + state.Open +
                  " | H: " + state.High +
                  " | L: " + state.Low +
                  " | C: " + state.Close +
                  " | V: " + state.Volume);

            if (AlertSessionComplete)
            {
                Notify(
                    "SESSION|" + key + "|" + state.StartTime.ToString("yyyyMMddHHmm"),
                    "**" + ShortName(state.InstrumentName) + " " +
                    state.SessionName + " session complete** | O " +
                    FormatPrice(state.Open) + " | H " +
                    FormatPrice(state.High) + " | L " +
                    FormatPrice(state.Low) + " | C " +
                    FormatPrice(state.Close),
                    3600);
            }
        }

        private void PrintCurrentSession(string instrumentName)
        {
            lock (sessionLock)
            {
                foreach (KeyValuePair<string, SessionState> pair in activeSessions)
                {
                    SessionState s = pair.Value;

                    if (s.InstrumentName != instrumentName)
                        continue;

                    Print("CURRENT SESSION | " + s.InstrumentName + " | " +
                          s.SessionName +
                          " | O: " + s.Open +
                          " | H: " + s.High +
                          " | L: " + s.Low +
                          " | C: " + s.Close);
                }
            }
        }

        // Completed sessions: the most recent one of each type (Asia / London / US),
        // EXCEPT the type you are currently in. So:
        //   in Asia   -> previous London + previous US
        //   in London -> previous Asia  + previous US
        //   in US     -> previous Asia  + previous London
        //   between sessions (16:00-17:00 CT) -> all three
        // The current session's own developing high/low is still checked as before.
        private void DetectSessionLevelEvents(
            string instrumentName,
            DateTime time,
            double previousClose,
            double currentClose,
            double barHigh,
            double barLow)
        {
            Instrument instrument = Instrument.GetInstrument(instrumentName);

            double tickSize = instrument != null
                ? instrument.MasterInstrument.TickSize
                : 0.0;

            double revisitDistance = tickSize * RevisitResetTicks;

            // Which session are we in right now? false = between sessions.
            string currentSessionName;
            DateTime currentSessionStart;
            DateTime currentSessionEnd;
            bool inSession = TryGetSession(
                time,
                out currentSessionName,
                out currentSessionStart,
                out currentSessionEnd);

            // Completed sessions (latest of each type only, see previousSessions)
            foreach (KeyValuePair<string, SessionState> pair in previousSessions)
            {
                SessionState session = pair.Value;

                if (session.InstrumentName != instrumentName ||
                    time <= session.EndTime)
                    continue;

                // Skip the previous session of the type we are in right now
                // (e.g. no previous Asia while we are in Asia).
                if (inSession && session.SessionName == currentSessionName)
                    continue;

                CheckSessionLevel(
                    instrumentName, session, "HIGH", session.High,
                    previousClose, currentClose, barHigh, barLow,
                    time, revisitDistance);

                CheckSessionLevel(
                    instrumentName, session, "LOW", session.Low,
                    previousClose, currentClose, barHigh, barLow,
                    time, revisitDistance);
            }

            // Active session (developing Asia / London / US)
            foreach (KeyValuePair<string, SessionState> pair in activeSessions)
            {
                SessionState session = pair.Value;

                if (session.InstrumentName != instrumentName)
                    continue;

                if (time < session.StartTime || time > session.EndTime)
                    continue;

                CheckSessionLevel(
                    instrumentName, session, "HIGH", session.High,
                    previousClose, currentClose, barHigh, barLow,
                    time, revisitDistance);

                CheckSessionLevel(
                    instrumentName, session, "LOW", session.Low,
                    previousClose, currentClose, barHigh, barLow,
                    time, revisitDistance);
            }
        }

        // =========================================================
        // UPDATED LEVEL CHECKING
        // A breakout does not also generate a duplicate level-cross
        // alert for the same move.
        // =========================================================
        private void CheckSessionLevel(
            string instrumentName,
            SessionState session,
            string levelName,
            double level,
            double previousClose,
            double currentClose,
            double barHigh,
            double barLow,
            DateTime time,
            double revisitDistance)
        {
            string levelKey =
                instrumentName + "|" +
                session.SessionName + "|" +
                session.StartTime.ToString("yyyyMMddHHmm") + "|" +
                levelName;

            string activeKey = instrumentName + "|" + session.SessionName;
            bool isCurrentSessionLevel =
                activeSessions.TryGetValue(activeKey, out SessionState activeLevelSession) &&
                activeLevelSession.StartTime == session.StartTime;

            // For a developing session, report a fresh session extreme as
            // NEW_HIGH / NEW_LOW instead of repeatedly calling it a breakout.
            // The event cooldown below limits these notices to once per 15 minutes.
            bool madeNewHigh =
                isCurrentSessionLevel && levelName == "HIGH" && barHigh > level;
            bool madeNewLow =
                isCurrentSessionLevel && levelName == "LOW" && barLow < level;

            bool breakoutUp =
                !isCurrentSessionLevel &&
                levelName == "HIGH" &&
                previousClose <= level &&
                currentClose > level;

            bool breakoutDown =
                !isCurrentSessionLevel &&
                levelName == "LOW" &&
                previousClose >= level &&
                currentClose < level;

            if (EnableBreakoutAlerts)
            {
                if (madeNewHigh)
                {
                    PrintLevelEvent(
                        "NEW_HIGH", instrumentName, session,
                        levelName, barHigh, currentClose, time);
                }
                else if (madeNewLow)
                {
                    PrintLevelEvent(
                        "NEW_LOW", instrumentName, session,
                        levelName, barLow, currentClose, time);
                }
                else if (breakoutUp)
                {
                    PrintLevelEvent(
                        "BREAKOUT_UP", instrumentName, session,
                        levelName, level, currentClose, time);
                }
                else if (breakoutDown)
                {
                    PrintLevelEvent(
                        "BREAKOUT_DOWN", instrumentName, session,
                        levelName, level, currentClose, time);
                }
            }

            if (EnableLevelCrossAlerts)
            {
                bool crossedUp =
                    previousClose < level && currentClose >= level;

                bool crossedDown =
                    previousClose > level && currentClose <= level;

                // Suppress a cross alert when the same price move is already
                // classified as a breakout. Other legitimate crosses remain.
                if (crossedUp && !breakoutUp)
                {
                    PrintLevelEvent(
                        "LEVEL_CROSS_UP", instrumentName, session,
                        levelName, level, currentClose, time);
                }
                else if (crossedDown && !breakoutDown)
                {
                    PrintLevelEvent(
                        "LEVEL_CROSS_DOWN", instrumentName, session,
                        levelName, level, currentClose, time);
                }
            }

            if (EnableRevisitAlerts && revisitDistance > 0 &&
                !madeNewHigh && !madeNewLow && !breakoutUp && !breakoutDown)
            {
                SessionState currentSession;
                bool oldLevelInvalidated = false;

                if (activeSessions.TryGetValue(activeKey, out currentSession) &&
                    currentSession.StartTime > session.StartTime)
                {
                    if (levelName == "LOW" &&
                        Math.Min(currentSession.Low, barLow) < level)
                    {
                        oldLevelInvalidated = true;
                    }
                    else if (levelName == "HIGH" &&
                        Math.Max(currentSession.High, barHigh) > level)
                    {
                        oldLevelInvalidated = true;
                    }
                }

                if (oldLevelInvalidated)
                {
                    revisitArmed.Remove(levelKey);
                }
                else
                {
                    if (Math.Abs(previousClose - level) >= revisitDistance)
                        revisitArmed[levelKey] = true;

                    bool touchedLevel = barLow <= level && barHigh >= level;

                    if (touchedLevel &&
                        revisitArmed.TryGetValue(levelKey, out bool armed) &&
                        armed)
                    {
                        PrintLevelEvent(
                            "LEVEL_REVISIT", instrumentName, session,
                            levelName, level, currentClose, time);

                        revisitArmed[levelKey] = false;
                    }
                }
            }
        }

        // =========================================================
        // UPDATED LEVEL EVENT FORMATTING
        // All level alerts include the Central Time timestamp.
        // =========================================================
        private void PrintLevelEvent(
            string eventName,
            string instrumentName,
            SessionState session,
            string levelName,
            double level,
            double currentPrice,
            DateTime time)
        {
            Print("SESSION LEVEL EVENT | " + eventName + " | " +
                  instrumentName +
                  " | Reference: " + session.SessionName +
                  " | Level: " + levelName +
                  " | Price: " + currentPrice +
                  " | Level Price: " + level +
                  " | Time: " + time.ToString("yyyy-MM-dd HH:mm:ss"));

            string verb =
                eventName == "NEW_HIGH" || eventName == "NEW_LOW" ? "made a new" :
                eventName == "BREAKOUT_UP" ? "broke above" :
                eventName == "BREAKOUT_DOWN" ? "broke below" :
                eventName == "LEVEL_CROSS_UP" ? "crossed up through" :
                eventName == "LEVEL_CROSS_DOWN" ? "crossed down through" :
                "revisited";

            bool alertOn =
                eventName.StartsWith("BREAKOUT") ||
                eventName.StartsWith("NEW_") ? AlertBreakouts :
                eventName.StartsWith("LEVEL_CROSS") ? AlertLevelCrosses :
                AlertRevisits;

            if (alertOn)
            {
                string message =
                    "**" + ShortName(instrumentName) + "** " +
                    verb + " " +
                    session.SessionName + " " +
                    levelName.ToLower() + " " +
                    FormatPrice(level) +
                    " at " + time.ToString("HH:mm") + " CT" +
                    " | price " + FormatPrice(currentPrice);

                string alertKey;
                int cooldownSeconds;

                if (eventName == "LEVEL_REVISIT")
                {
                    // One revisit notification per instrument per 15 minutes,
                    // even if multiple session levels are touched in that window.
                    alertKey = "LEVEL|LEVEL_REVISIT|" + instrumentName;
                    cooldownSeconds = 900;
                }
                else if (eventName == "NEW_HIGH" || eventName == "NEW_LOW")
                {
                    // A developing session can make a new extreme every bar;
                    // limit its Discord notice to one per instrument/session/side per 15 minutes.
                    alertKey = "LEVEL|" + eventName + "|" + instrumentName + "|" +
                        session.SessionName + "|" +
                        session.StartTime.ToString("yyyyMMddHHmm");
                    cooldownSeconds = 900;
                }
                else
                {
                    alertKey = "LEVEL|" + eventName + "|" +
                        instrumentName + "|" +
                        session.SessionName + "|" +
                        session.StartTime.ToString("yyyyMMddHHmm") + "|" +
                        levelName;
                    cooldownSeconds = AlertCooldownSeconds;
                }

                Notify(alertKey, message, cooldownSeconds);
            }
        }
    }
}