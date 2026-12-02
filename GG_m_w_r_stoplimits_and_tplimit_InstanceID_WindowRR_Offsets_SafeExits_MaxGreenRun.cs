#region Using declarations
using System;
using NinjaTrader.Cbi;
using NinjaTrader.Gui;
using NinjaTrader.Gui.Chart;
using NinjaTrader.Data;
using NinjaTrader.NinjaScript;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Collections.Generic;
#endregion

namespace NinjaTrader.NinjaScript.Strategies
{
    public class GGLongTimeWinStopLimitTPlimitGAPWindowRROffsetsSafeExitsGreenRun : Strategy
    {
        // Bump on every behaviour change; printed at startup and shown as the
        // strategy description, so the Output window shows which build is running.
        private const string ScriptVersion = "2026.12.03";

        private Order longOrder;
        private Order entryTimeoutOrder;
        private DateTime entryTriggeredAt = Core.Globals.MinDate;
        private bool entryTimeoutCancelRequested;
        private DateTime lastEntryTimeoutCancelAttempt = Core.Globals.MinDate;
        private int entryTimeoutExecuted;
        // Stop-limit escape runs independently of Calculate.OnBarClose.
        private System.Timers.Timer stopFallbackTimer;
        private int stopFallbackTimerQueued;
        private DateTime stopTriggeredAt = Core.Globals.MinDate;
        private bool stopFallbackRequested;
        private bool stopFallbackSubmitting;
        private DateTime lastStopFallbackAttempt = Core.Globals.MinDate;
        private Order stopFallbackOrder;
        private Order stopFallbackEntryOrder;
        private readonly Dictionary<Order, int> stopFallbackExecutions = new Dictionary<Order, int>();
        private string StopFallbackName => $"StopTimeoutExit_{InstanceId}";
        private double pendingStopPrice;
        private double entryPrice;
        private double riskPerTrade;
        private double pendingRiskReward;
        private double positionRiskReward;
        private bool takeProfitSubmitted;
        private readonly object exitOrdersSync = new object();
        private readonly List<Order> stopOrders = new List<Order>();
        private readonly List<Order> takeProfitOrders = new List<Order>();
        private DateTime lastFlattenDate = Core.Globals.MinDate;
        private bool lastWindowState = false;
        private SessionIterator sessionIterator;
        // Bar whose signal priced the working entry order; drives EntryExpiryBars.
        private int entryOrderBar = -1;
        private DateTime entryOrderBarTime = Core.Globals.MinDate;

        // Derived signal names — all unique per instance to prevent cross-instance interference
        private string EntrySignalName    => $"Long1_{InstanceId}";
        private string StopLossSignalName => $"StopLimit_{InstanceId}";
        private string StopMarketName     => $"StopMarket_{InstanceId}";
        private string StopRejectExitName => $"StopRejectExit_{InstanceId}";
        private string TakeProfitName     => $"RR_Limit_{InstanceId}";
        private string FlattenName        => $"DailyFlatten_{InstanceId}";
        private int EntryQuantity         => UseCustomQuantity ? CustomQuantity : DefaultQuantity;

		// ===== INSTANCE ID =====
		[NinjaScriptProperty]
		[Display(Name = "Instance ID", Order = 0, GroupName = "Risk Management",
		         Description = "Unique ID per chart instance — prevents cross-instance order interference when running multiple copies")]
		public int InstanceId { get; set; }

        [NinjaScriptProperty]
        [Display(Name = "Use Custom Quantity", Order = 2, GroupName = "Risk Management")]
        public bool UseCustomQuantity { get; set; }

        [NinjaScriptProperty]
        [Range(1, int.MaxValue)]
        [Display(Name = "Custom Quantity", Order = 3, GroupName = "Risk Management")]
        public int CustomQuantity { get; set; }
		
		// ===== OFFSETS =====
        [NinjaScriptProperty]
        [Range(0, int.MaxValue)]
        [Display(Name = "Exit Offset (ticks)", Order = 5, GroupName = "Risk Management")]
        public int ExitOffset { get; set; }

        // ===== PROP FIRM 30% NEGATIVE P&L (MAE) LIMIT =====
        [NinjaScriptProperty]
        [Range(0.0, double.MaxValue)]
        [Display(Name = "Account starting balance", Order = 6, GroupName = "Risk Management",
                 Description = "This account's starting balance: 25000 on a 25K account, 50000 on a 50K account. With the drawdown it sets PropFirm's 30% negative P&L limit. 0 = not set: every entry is skipped.")]
        public double AccountStartBalance { get; set; }

        [NinjaScriptProperty]
        [Range(0.0, double.MaxValue)]
        [Display(Name = "Account trailing drawdown", Order = 7, GroupName = "Risk Management",
                 Description = "This account's max trailing drawdown in dollars: 1500 on a 25K account, 2500 on a 50K account. 0 = not set: every entry is skipped.")]
        public double AccountDrawdown { get; set; }

        // ===== GREEN-RUN ENTRY FILTER =====
        [NinjaScriptProperty]
        [Range(0, int.MaxValue)]
        [Display(Name = "MaxGreenRun (0 = off)", Order = 0, GroupName = "Entry Filters",
                 Description = "Maximum consecutive green candles ending at the signal, including the signal. 0 disables the cap. Red/doji bars break the run. Rejected green signals cancel the pending entry.")]
        public int MaxGreenRun { get; set; }

        [NinjaScriptProperty]
        [Range(0, int.MaxValue)]
        [Display(Name = "Entry expiry (bars, 0 = off)", Order = 1, GroupName = "Entry Filters",
                 Description = "Cancel a pending entry whose buy stop was not reached within this many bars after its signal. A new signal that re-prices the entry restarts the count. A reached but unfilled entry keeps the 25-minute timeout.")]
        public int EntryExpiryBars { get; set; }

        // ===== RISK/REWARD BY TIME WINDOW =====
        [NinjaScriptProperty]
        [Range(0.0, double.MaxValue)]
        [Display(Name="00:00-01:00", Order=0, GroupName="Window Risk/Reward")]
        public double RR00 { get; set; }

        [NinjaScriptProperty]
        [Range(0.0, double.MaxValue)]
        [Display(Name="01:00-02:00", Order=1, GroupName="Window Risk/Reward")]
        public double RR01 { get; set; }

        [NinjaScriptProperty]
        [Range(0.0, double.MaxValue)]
        [Display(Name="02:00-03:00", Order=2, GroupName="Window Risk/Reward")]
        public double RR02 { get; set; }

        [NinjaScriptProperty]
        [Range(0.0, double.MaxValue)]
        [Display(Name="03:00-04:00", Order=3, GroupName="Window Risk/Reward")]
        public double RR03 { get; set; }

        [NinjaScriptProperty]
        [Range(0.0, double.MaxValue)]
        [Display(Name="04:00-05:00", Order=4, GroupName="Window Risk/Reward")]
        public double RR04 { get; set; }

        [NinjaScriptProperty]
        [Range(0.0, double.MaxValue)]
        [Display(Name="05:00-06:00", Order=5, GroupName="Window Risk/Reward")]
        public double RR05 { get; set; }

        [NinjaScriptProperty]
        [Range(0.0, double.MaxValue)]
        [Display(Name="06:00-07:00", Order=6, GroupName="Window Risk/Reward")]
        public double RR06 { get; set; }

        [NinjaScriptProperty]
        [Range(0.0, double.MaxValue)]
        [Display(Name="07:00-08:00", Order=7, GroupName="Window Risk/Reward")]
        public double RR07 { get; set; }

        [NinjaScriptProperty]
        [Range(0.0, double.MaxValue)]
        [Display(Name="08:00-09:00", Order=8, GroupName="Window Risk/Reward")]
        public double RR08 { get; set; }

        [NinjaScriptProperty]
        [Range(0.0, double.MaxValue)]
        [Display(Name="09:00-10:00", Order=9, GroupName="Window Risk/Reward")]
        public double RR09 { get; set; }

        [NinjaScriptProperty]
        [Range(0.0, double.MaxValue)]
        [Display(Name="10:00-11:00", Order=10, GroupName="Window Risk/Reward")]
        public double RR10 { get; set; }

        [NinjaScriptProperty]
        [Range(0.0, double.MaxValue)]
        [Display(Name="11:00-12:00", Order=11, GroupName="Window Risk/Reward")]
        public double RR11 { get; set; }

        [NinjaScriptProperty]
        [Range(0.0, double.MaxValue)]
        [Display(Name="12:00-13:00", Order=12, GroupName="Window Risk/Reward")]
        public double RR12 { get; set; }

        [NinjaScriptProperty]
        [Range(0.0, double.MaxValue)]
        [Display(Name="13:00-14:00", Order=13, GroupName="Window Risk/Reward")]
        public double RR13 { get; set; }

        [NinjaScriptProperty]
        [Range(0.0, double.MaxValue)]
        [Display(Name="14:00-15:00", Order=14, GroupName="Window Risk/Reward")]
        public double RR14 { get; set; }

        [NinjaScriptProperty]
        [Range(0.0, double.MaxValue)]
        [Display(Name="15:00-16:00", Order=15, GroupName="Window Risk/Reward")]
        public double RR15 { get; set; }

        [NinjaScriptProperty]
        [Range(0.0, double.MaxValue)]
        [Display(Name="16:00-17:00", Order=16, GroupName="Window Risk/Reward")]
        public double RR16 { get; set; }

        [NinjaScriptProperty]
        [Range(0.0, double.MaxValue)]
        [Display(Name="17:00-18:00", Order=17, GroupName="Window Risk/Reward")]
        public double RR17 { get; set; }

        [NinjaScriptProperty]
        [Range(0.0, double.MaxValue)]
        [Display(Name="18:00-19:00", Order=18, GroupName="Window Risk/Reward")]
        public double RR18 { get; set; }

        [NinjaScriptProperty]
        [Range(0.0, double.MaxValue)]
        [Display(Name="19:00-20:00", Order=19, GroupName="Window Risk/Reward")]
        public double RR19 { get; set; }

        [NinjaScriptProperty]
        [Range(0.0, double.MaxValue)]
        [Display(Name="20:00-21:00", Order=20, GroupName="Window Risk/Reward")]
        public double RR20 { get; set; }

        [NinjaScriptProperty]
        [Range(0.0, double.MaxValue)]
        [Display(Name="21:00-22:00", Order=21, GroupName="Window Risk/Reward")]
        public double RR21 { get; set; }

        [NinjaScriptProperty]
        [Range(0.0, double.MaxValue)]
        [Display(Name="22:00-23:00", Order=22, GroupName="Window Risk/Reward")]
        public double RR22 { get; set; }

        [NinjaScriptProperty]
        [Range(0.0, double.MaxValue)]
        [Display(Name="23:00-00:00", Order=23, GroupName="Window Risk/Reward")]
        public double RR23 { get; set; }

        // ===== TIME WINDOW INPUTS =====
		[NinjaScriptProperty]
		[Display(Name = "Use Trade Window", Order = 0, GroupName = "Trade Windows")]
		[Browsable(false)]
		public bool UseTradeWindow { get; set; }

        [NinjaScriptProperty]
        [Display(Name="00:00–01:00", Order=1, GroupName="Trade Windows")]
        [Browsable(false)]
        public bool W00 { get; set; }

		[NinjaScriptProperty]
		[Display(Name="01:00–02:00", Order=2, GroupName="Trade Windows")]
		[Browsable(false)]
		public bool W01 { get; set; }

		[NinjaScriptProperty]
		[Display(Name="02:00–03:00", Order=3, GroupName="Trade Windows")]
		[Browsable(false)]
		public bool W02 { get; set; }

		[NinjaScriptProperty]
		[Display(Name="03:00–04:00", Order=4, GroupName="Trade Windows")]
		[Browsable(false)]
		public bool W03 { get; set; }

		[NinjaScriptProperty]
		[Display(Name="04:00–05:00", Order=5, GroupName="Trade Windows")]
		[Browsable(false)]
		public bool W04 { get; set; }

		[NinjaScriptProperty]
		[Display(Name="05:00–06:00", Order=6, GroupName="Trade Windows")]
		[Browsable(false)]
		public bool W05 { get; set; }

		[NinjaScriptProperty]
		[Display(Name="06:00–07:00", Order=7, GroupName="Trade Windows")]
		[Browsable(false)]
		public bool W06 { get; set; }

		[NinjaScriptProperty]
		[Display(Name="07:00–08:00", Order=8, GroupName="Trade Windows")]
		[Browsable(false)]
		public bool W07 { get; set; }

		[NinjaScriptProperty]
		[Display(Name="08:00–09:00", Order=9, GroupName="Trade Windows")]
		[Browsable(false)]
		public bool W08 { get; set; }

		[NinjaScriptProperty]
		[Display(Name="09:00–10:00", Order=10, GroupName="Trade Windows")]
		[Browsable(false)]
		public bool W09 { get; set; }

		[NinjaScriptProperty]
		[Display(Name="10:00–11:00", Order=11, GroupName="Trade Windows")]
		[Browsable(false)]
		public bool W10 { get; set; }

		[NinjaScriptProperty]
		[Display(Name="11:00–12:00", Order=12, GroupName="Trade Windows")]
		[Browsable(false)]
		public bool W11 { get; set; }

		[NinjaScriptProperty]
		[Display(Name="12:00–13:00", Order=13, GroupName="Trade Windows")]
		[Browsable(false)]
		public bool W12 { get; set; }

		[NinjaScriptProperty]
		[Display(Name="13:00–14:00", Order=14, GroupName="Trade Windows")]
		[Browsable(false)]
		public bool W13 { get; set; }

		[NinjaScriptProperty]
		[Display(Name="14:00–15:00", Order=15, GroupName="Trade Windows")]
		[Browsable(false)]
		public bool W14 { get; set; }

		[NinjaScriptProperty]
		[Display(Name="15:00–16:00", Order=16, GroupName="Trade Windows")]
		[Browsable(false)]
		public bool W15 { get; set; }

		[NinjaScriptProperty]
		[Display(Name="16:00–17:00", Order=17, GroupName="Trade Windows")]
		[Browsable(false)]
		public bool W16 { get; set; }

		[NinjaScriptProperty]
		[Display(Name="17:00–18:00", Order=18, GroupName="Trade Windows")]
		[Browsable(false)]
		public bool W17 { get; set; }

		[NinjaScriptProperty]
		[Display(Name="18:00–19:00", Order=19, GroupName="Trade Windows")]
		[Browsable(false)]
		public bool W18 { get; set; }

		[NinjaScriptProperty]
		[Display(Name="19:00–20:00", Order=20, GroupName="Trade Windows")]
		[Browsable(false)]
		public bool W19 { get; set; }

		[NinjaScriptProperty]
		[Display(Name="20:00–21:00", Order=21, GroupName="Trade Windows")]
		[Browsable(false)]
		public bool W20 { get; set; }

		[NinjaScriptProperty]
		[Display(Name="21:00–22:00", Order=22, GroupName="Trade Windows")]
		[Browsable(false)]
		public bool W21 { get; set; }

		[NinjaScriptProperty]
		[Display(Name="22:00–23:00", Order=23, GroupName="Trade Windows")]
		[Browsable(false)]
		public bool W22 { get; set; }

		[NinjaScriptProperty]
		[Display(Name="23:00–00:00", Order=24, GroupName="Trade Windows")]
		[Browsable(false)]
		public bool W23 { get; set; }

        private bool[] tradeWindows;
        private double[] windowRiskRewards;

        protected override void OnStateChange()
        {
            if (State == State.SetDefaults)
            {
                Name = "GGLongTimeWinStopLimitTPlimitGAPWindowRROffsetsSafeExitsGreenRun";
                Description = "Version " + ScriptVersion;
                Calculate = Calculate.OnBarClose;
                EntriesPerDirection = 1;
                EntryHandling = EntryHandling.UniqueEntries;
                BarsRequiredToTrade = 5;
                IsExitOnSessionCloseStrategy = true;
                ExitOnSessionCloseSeconds = 30;
                StartBehavior = StartBehavior.ImmediatelySubmit;
                IsUnmanaged = false;
                RealtimeErrorHandling = RealtimeErrorHandling.IgnoreAllErrors;
                InstanceId = 1;
                UseCustomQuantity = false;
                CustomQuantity = 1;
                ExitOffset = 0;
                AccountStartBalance = 0; // Not set: no entries until the account plan is entered.
                AccountDrawdown = 0;
                MaxGreenRun = 0; // Disabled by default, matching the MT5 variant.
                EntryExpiryBars = 0; // Off by default: untriggered entries stay working.
                UseTradeWindow = true;
                RR00 = RR01 = RR02 = RR03 = RR04 = RR05 = 0.0;
                RR06 = RR07 = RR08 = RR09 = RR10 = RR11 = 0.0;
                RR12 = RR13 = RR14 = RR15 = RR16 = RR17 = 0.0;
                RR18 = RR19 = RR20 = RR21 = RR22 = RR23 = 0.0;
            }
            else if (State == State.DataLoaded)
            {
                sessionIterator = new SessionIterator(Bars);

                W00 = RR00 > 0; W01 = RR01 > 0; W02 = RR02 > 0; W03 = RR03 > 0;
                W04 = RR04 > 0; W05 = RR05 > 0; W06 = RR06 > 0; W07 = RR07 > 0;
                W08 = RR08 > 0; W09 = RR09 > 0; W10 = RR10 > 0; W11 = RR11 > 0;
                W12 = RR12 > 0; W13 = RR13 > 0; W14 = RR14 > 0; W15 = RR15 > 0;
                W16 = RR16 > 0; W17 = RR17 > 0; W18 = RR18 > 0; W19 = RR19 > 0;
                W20 = RR20 > 0; W21 = RR21 > 0; W22 = RR22 > 0; W23 = RR23 > 0;
                UseTradeWindow = true;

                tradeWindows = new bool[]
                {
                    W00, W01, W02, W03, W04, W05,
                    W06, W07, W08, W09, W10, W11,
                    W12, W13, W14, W15, W16, W17,
                    W18, W19, W20, W21, W22, W23
                };
                windowRiskRewards = new double[]
                {
                    RR00, RR01, RR02, RR03, RR04, RR05, RR06, RR07,
                    RR08, RR09, RR10, RR11, RR12, RR13, RR14, RR15,
                    RR16, RR17, RR18, RR19, RR20, RR21, RR22, RR23
                };
            }
            else if (State == State.Realtime)
            {
                ResetEntryTimeoutTracking();
                longOrder = null;
                pendingStopPrice = 0;
                entryPrice = 0;
                riskPerTrade = 0;
                pendingRiskReward = 0;
                positionRiskReward = 0;
                ResetExitTracking();
                Print($"=== Strategy entering REALTIME mode (Instance {InstanceId}, signal={EntrySignalName}, version {ScriptVersion}) ===");
                ReportMaeLimitSetup();
                StartStopFallbackTimer();
            }
            else if (State == State.Terminated)
            {
                StopStopFallbackTimer();
            }
        }

        protected override void OnMarketData(MarketDataEventArgs marketDataUpdate)
        {
            if (marketDataUpdate.MarketDataType == MarketDataType.Last)
            {
                ObserveEntryTrigger(marketDataUpdate.Price);
                ObserveStopTrigger(marketDataUpdate.Price);
            }
        }



        private void ResetEntryTimeoutTracking()
        {
            lock (exitOrdersSync)
            {
                entryTimeoutOrder = null;
                entryTriggeredAt = Core.Globals.MinDate;
                entryTimeoutCancelRequested = false;
                lastEntryTimeoutCancelAttempt = Core.Globals.MinDate;
                entryTimeoutExecuted = 0;
            }
        }

        private void TrackEntryTimeoutOrder(Order order, OrderState state, int filled, int quantity)
        {
            lock (exitOrdersSync)
            {
                if (entryTimeoutOrder != order)
                {
                    // Ignore late terminal callbacks for an older entry. A new
                    // live Order object starts a new watch; repricing the same
                    // object preserves its original trigger and deadline.
                    if (Order.IsTerminalState(state))
                        return;
                    ResetEntryTimeoutTracking();
                    entryTimeoutOrder = order;
                }
                if (filled > 0 && filled < quantity && entryTriggeredAt == Core.Globals.MinDate)
                    entryTriggeredAt = Core.Globals.Now;
            }
        }

        private void RecordEntryTimeoutExecution(Execution execution, int quantity)
        {
            if (execution == null || execution.Order == null || quantity <= 0)
                return;
            lock (exitOrdersSync)
                if (execution.Order == entryTimeoutOrder)
                    entryTimeoutExecuted += quantity;
        }

        private void ObserveEntryTrigger(double lastPrice)
        {
            if (State != State.Realtime || lastPrice <= 0)
                return;
            lock (exitOrdersSync)
            {
                Order order = entryTimeoutOrder;
                // Only an order the broker has acknowledged can trigger. A price at the
                // level while the order is still in flight usually means the broker will
                // reject it (2026-11-13), not that it triggered.
                if (order == null || Order.IsTerminalState(order.OrderState)
                    || order.OrderState == OrderState.Initialized || order.OrderState == OrderState.Submitted
                    || order.OrderType != OrderType.StopLimit || order.OrderAction != OrderAction.Buy
                    || order.StopPrice <= 0 || lastPrice < order.StopPrice
                    || entryTriggeredAt != Core.Globals.MinDate)
                    return;
                entryTriggeredAt = Core.Globals.Now;
                Print($"[{entryTriggeredAt}] [{EntrySignalName}] Buy stop price reached at {lastPrice}; "
                    + "unfilled entry quantity will be cancelled after 25 minutes");
            }
        }

        private bool IsEntryTimeoutSettled()
        {
            return entryTimeoutOrder == null || (Order.IsTerminalState(entryTimeoutOrder.OrderState)
                && entryTimeoutOrder.Filled <= entryTimeoutExecuted);
        }

        private bool IsEntryTimeoutCancellationPending()
        {
            lock (exitOrdersSync)
                return entryTimeoutCancelRequested && !IsEntryTimeoutSettled();
        }

        private void CheckEntryTimeout()
        {
            if (State != State.Realtime)
                return;
            Order order;
            DateTime now = Core.Globals.Now;
            lock (exitOrdersSync)
            {
                order = entryTimeoutOrder;
                if (order == null)
                    return;
                if (Order.IsTerminalState(order.OrderState))
                {
                    // Let executions that raced the cancel reach position/stop
                    // management before allowing another entry.
                    if (IsEntryTimeoutSettled())
                        ResetEntryTimeoutTracking();
                    return;
                }
                if (entryTriggeredAt == Core.Globals.MinDate || (now - entryTriggeredAt).TotalMinutes < 25)
                    return;
                if (!entryTimeoutCancelRequested)
                {
                    entryTimeoutCancelRequested = true;
                    Print($"[{now}] [{EntrySignalName}] Entry timeout after 25 minutes: cancelling "
                        + $"unfilled buy quantity={Math.Max(0, order.Quantity - order.Filled)}");
                }
                if (order.OrderState == OrderState.CancelPending || order.OrderState == OrderState.CancelSubmitted
                    || (now - lastEntryTimeoutCancelAttempt).TotalSeconds < 1)
                    return;
                lastEntryTimeoutCancelAttempt = now;
            }
            try { CancelOrder(order); }
            catch (Exception ex)
            {
                Print($"[{now}] [{EntrySignalName}] Entry timeout cancellation failed: {ex.Message}; will retry");
            }
        }

        private void StartStopFallbackTimer()
        {
            stopFallbackTimer = new System.Timers.Timer(500);
            stopFallbackTimer.Elapsed += OnStopFallbackTimer;
            stopFallbackTimer.Start();
        }

        private void StopStopFallbackTimer()
        {
            if (stopFallbackTimer == null)
                return;
            stopFallbackTimer.Stop();
            stopFallbackTimer.Elapsed -= OnStopFallbackTimer;
            stopFallbackTimer.Dispose();
            stopFallbackTimer = null;
        }

        private void OnStopFallbackTimer(object sender, System.Timers.ElapsedEventArgs e)
        {
            if (State != State.Realtime
                || System.Threading.Interlocked.Exchange(ref stopFallbackTimerQueued, 1) != 0)
                return;
            try
            {
                TriggerCustomEvent(o =>
                {
                    try
                    {
                        CheckStopFallback();
                        CheckEntryTimeout();
                    }
                    finally { System.Threading.Interlocked.Exchange(ref stopFallbackTimerQueued, 0); }
                }, null);
            }
            catch (Exception ex)
            {
                System.Threading.Interlocked.Exchange(ref stopFallbackTimerQueued, 0);
                if (State == State.Realtime)
                    Print($"[{EntrySignalName}] Stop timeout timer error: {ex.Message}");
            }
        }

        private void ObserveStopTrigger(double lastPrice)
        {
            if (State != State.Realtime || lastPrice <= 0)
                return;
            lock (exitOrdersSync)
            {
                if (stopTriggeredAt != Core.Globals.MinDate || stopFallbackRequested)
                    return;
                foreach (Order order in stopOrders)
                {
                    if (order != null && !Order.IsTerminalState(order.OrderState)
                        && order.OrderType == OrderType.StopLimit && order.OrderAction == OrderAction.Sell
                        && order.StopPrice > 0 && lastPrice <= order.StopPrice)
                    {
                        stopTriggeredAt = Core.Globals.Now;
                        Report($"[{stopTriggeredAt}] [{EntrySignalName}] Stop price reached at {lastPrice}; "
                            + "unfilled stop quantity will exit at market after 60 seconds", LogLevel.Warning);
                        return;
                    }
                }
            }
        }

        private bool IsStopFallbackActive()
        {
            lock (exitOrdersSync)
                // A stopped-out partial entry can be flat while its unfilled buy
                // remainder is still live. Keep bar logic from resetting its clock.
                return stopFallbackRequested || (stopTriggeredAt != Core.Globals.MinDate
                    && Position.MarketPosition == MarketPosition.Flat
                    && !IsStopFallbackOrderSettled(stopFallbackEntryOrder));
        }

        private void ResetStopFallback()
        {
            lock (exitOrdersSync)
            {
                stopTriggeredAt = Core.Globals.MinDate;
                stopFallbackRequested = false;
                stopFallbackSubmitting = false;
                lastStopFallbackAttempt = Core.Globals.MinDate;
                stopFallbackOrder = null;
                stopFallbackEntryOrder = null;
                stopFallbackExecutions.Clear();
            }
        }

        private void RecordStopFallbackExecution(Execution execution, int quantity)
        {
            if (execution == null || execution.Order == null || quantity <= 0)
                return;
            Order order = execution.Order;
            if (order.Name != EntrySignalName && order.Name != StopLossSignalName
                && order.Name != TakeProfitName && order.Name != StopFallbackName)
                return;
            lock (exitOrdersSync)
            {
                int executed;
                stopFallbackExecutions.TryGetValue(order, out executed);
                stopFallbackExecutions[order] = executed + quantity;
                if (order.Name == StopFallbackName && order.OrderState == OrderState.Filled
                    && executed + quantity >= order.Filled)
                    stopFallbackOrder = null;
            }
        }

        private bool IsStopFallbackOrderSettled(Order order)
        {
            if (order == null)
                return true;
            int executed;
            stopFallbackExecutions.TryGetValue(order, out executed);
            // A terminal order update can precede its execution callback. Wait for
            // that callback so Position.Quantity includes fills during cancellation.
            return Order.IsTerminalState(order.OrderState) && order.Filled <= executed;
        }

        private void CancelForStopFallback(Order order)
        {
            if (order == null || Order.IsTerminalState(order.OrderState)
                || order.OrderState == OrderState.CancelPending || order.OrderState == OrderState.CancelSubmitted)
                return;
            try { CancelOrder(order); }
            catch (Exception ex)
            {
                Print($"[{Core.Globals.Now}] [{EntrySignalName}] Stop timeout cancellation failed "
                    + $"for {order.Name}: {ex.Message}; will retry");
            }
        }

        private void CheckStopFallback()
        {
            if (State != State.Realtime)
                return;

            Order[] stops;
            Order[] targets;
            Order entry;
            DateTime now = Core.Globals.Now; // Follows Playback time as well as live time.
            lock (exitOrdersSync)
            {
                if (stopTriggeredAt == Core.Globals.MinDate && !stopFallbackRequested)
                    return;
                if (!stopFallbackRequested)
                {
                    if (Position.MarketPosition == MarketPosition.Flat
                        && IsStopFallbackOrderSettled(stopFallbackEntryOrder))
                    {
                        stopTriggeredAt = Core.Globals.MinDate;
                        return;
                    }
                    if ((now - stopTriggeredAt).TotalSeconds < 60)
                        return;
                    stopFallbackRequested = true;
                    Report($"[{now}] [{EntrySignalName}] Stop timeout: cancelling entry/stop/target orders "
                        + "before selling the remaining position at market", LogLevel.Warning);
                }
                stops = stopOrders.ToArray();
                targets = takeProfitOrders.ToArray();
                entry = stopFallbackEntryOrder;
            }

            // Never hold our tracking lock over a managed-order API call; it can
            // synchronously re-enter OnOrderUpdate/OnExecutionUpdate.
            CancelForStopFallback(entry);
            foreach (Order order in stops)
                CancelForStopFallback(order);
            foreach (Order order in targets)
                CancelForStopFallback(order);

            int remaining;
            lock (exitOrdersSync)
            {
                if (!IsStopFallbackOrderSettled(stopFallbackEntryOrder))
                    return;
                foreach (Order order in stopOrders)
                    if (!IsStopFallbackOrderSettled(order))
                        return;
                foreach (Order order in takeProfitOrders)
                    if (!IsStopFallbackOrderSettled(order))
                        return;
                if (stopFallbackSubmitting || (stopFallbackOrder != null
                    && (!IsStopFallbackOrderSettled(stopFallbackOrder)
                        || stopFallbackOrder.OrderState == OrderState.Filled)))
                    return;
                if (Position.MarketPosition == MarketPosition.Flat)
                {
                    ResetStopFallback();
                    return;
                }
                if (Position.MarketPosition != MarketPosition.Long || Position.Quantity <= 0
                    || (now - lastStopFallbackAttempt).TotalSeconds < 1)
                    return;
                remaining = Position.Quantity;
                stopFallbackSubmitting = true;
                lastStopFallbackAttempt = now;
            }

            try
            {
                Order submitted = ExitLong(0, remaining, StopFallbackName, EntrySignalName);
                lock (exitOrdersSync)
                {
                    if (submitted != null && !Order.IsTerminalState(submitted.OrderState))
                        stopFallbackOrder = submitted;
                }
                Report($"[{now}] [{EntrySignalName}] Stop timeout market exit quantity={remaining}: "
                    + (submitted == null ? "API returned no order; will retry" : submitted.OrderState.ToString()),
                    LogLevel.Warning);
            }
            catch (Exception ex)
            {
                Report($"[{now}] [{EntrySignalName}] Stop timeout market exit failed: {ex.Message}; will retry",
                    LogLevel.Warning);
            }
            finally
            {
                lock (exitOrdersSync)
                    stopFallbackSubmitting = false;
            }
        }

        private bool ExceedsMaxGreenRun()
        {
            if (MaxGreenRun <= 0)
                return false;

            // Calculate.OnBarClose: [0] is the just-closed signal candle.
            // Scan loaded bars directly so earlier greens still count after a
            // window/session boundary or the transition into realtime.
            int greenRun = 0;
            for (int barsAgo = 0; barsAgo <= CurrentBar; barsAgo++)
            {
                if (Close[barsAgo] <= Open[barsAgo])
                    break;

                greenRun++;
                if (greenRun > MaxGreenRun)
                    return true; // No need to scan beyond cap + 1 greens.
            }
            return false;
        }

        private bool IsTradeWindow(DateTime time)
        {
            return GetWindowRiskReward(time) > 0;
        }

        private double GetWindowRiskReward(DateTime time)
        {
            return windowRiskRewards[time.Hour];
        }

        // PropFirm legacy 30% negative P&L (MAE) limit: open loss may not exceed 30% of the
        // start-of-day profit, or 30% of the trailing drawdown until that profit reaches
        // the safety net (drawdown + 100). Start-of-day profit is NinjaTrader's
        // start-of-day cash minus the starting balance; if that cannot be read, the
        // drawdown is the basis. 0 until the account plan is set.
        private double GetMaeLimit()
        {
            if (!(AccountStartBalance > 0) || !(AccountDrawdown > 0)
                || double.IsInfinity(AccountStartBalance) || double.IsInfinity(AccountDrawdown))
                return 0;

            double sodCash = double.NaN;
            try
            {
                sodCash = Account.Get(AccountItem.SodCashValue, Currency.UsDollar);
            }
            catch (Exception ex)
            {
                Print($"[{Core.Globals.Now}] [{EntrySignalName}] ⚠️ Could not read start-of-day cash ({ex.Message}); "
                    + "using the trailing drawdown for the 30% limit");
            }
            double profit = sodCash - AccountStartBalance;
            bool aboveSafetyNet = !double.IsNaN(profit) && !double.IsInfinity(profit)
                && profit >= AccountDrawdown + 100;
            return 0.30 * (aboveSafetyNet ? profit : AccountDrawdown);
        }

        private void ReportMaeLimitSetup()
        {
            double limit = GetMaeLimit();
            if (limit > 0)
                Print($"[{EntrySignalName}] PropFirm 30% MAE limit today: {limit:F2} "
                    + $"(start={AccountStartBalance:F0}, drawdown={AccountDrawdown:F0})");
            else
                Report($"[{Core.Globals.Now}] [{EntrySignalName}] ⛔ Account starting balance and trailing drawdown "
                    + "are not set: every entry is skipped (PropFirm 30% negative P&L limit).", LogLevel.Alert);
        }

        // MT5 checks the window when the bar after the signal candle opens. Inside a
        // session that is the signal bar's close, Time[0]. The session's last bar is
        // stamped with the session end (e.g. 00:00), but NinjaTrader only processes it on
        // the next session's first tick, and MT5 only sees it once that session opens - so
        // it belongs to the next session's opening-hour window, as in the MT5 backtests.
        private DateTime GetSignalWindowTime()
        {
            if (sessionIterator == null)
                return Time[0];

            sessionIterator.GetNextSession(Time[0], true);
            if (Time[0] < sessionIterator.ActualSessionEnd)
                return Time[0];

            // Excluding the end stamp moves past the session this bar closed.
            sessionIterator.GetNextSession(Time[0], false);
            DateTime nextSessionBegin = sessionIterator.ActualSessionBegin;
            return nextSessionBegin > Time[0] ? nextSessionBegin : Time[0];
        }

        // With Calculate.OnBarClose the signal bar is closed by the first tick of the next
        // bar, which realtime Bars already holds. NaN when that bar is not available.
        private double GetNextBarHigh()
        {
            int next = CurrentBar + 1;
            return Bars != null && Bars.Count > next ? Bars.GetHigh(next) : double.NaN;
        }

        // Cancels the working entry when its buy stop was not reached within
        // EntryExpiryBars bars after the signal that priced it. A reached stop is
        // left to the 25-minute entry timeout.
        private void CancelExpiredEntry()
        {
            if (EntryExpiryBars <= 0 || entryOrderBar < 0 || !IsActiveOrder(longOrder)
                || CurrentBar - entryOrderBar < EntryExpiryBars || longOrder.Filled > 0
                || longOrder.OrderState == OrderState.CancelPending
                || longOrder.OrderState == OrderState.CancelSubmitted)
                return;
            lock (exitOrdersSync)
                if (entryTriggeredAt != Core.Globals.MinDate)
                    return;

            Print($"[{Time[0]}] [{EntrySignalName}] ⏱ Entry from {entryOrderBarTime} not triggered within "
                + $"{EntryExpiryBars} bars → cancelling pending order @ {longOrder.StopPrice}");
            CancelOrder(longOrder);
        }

        private bool IsActiveOrder(Order order)
        {
            return order != null &&
                (order.OrderState == OrderState.Submitted ||
                 order.OrderState == OrderState.Accepted ||
                 order.OrderState == OrderState.Working ||
                 order.OrderState == OrderState.PartFilled ||
                 order.OrderState == OrderState.ChangeSubmitted ||
                 order.OrderState == OrderState.CancelSubmitted);
        }

        private void TrackOrder(List<Order> orders, Order order)
        {
            if (order == null)
                return;

            lock (exitOrdersSync)
            {
                for (int i = 0; i < orders.Count; i++)
                {
                    if (orders[i] == order || orders[i].OrderId == order.OrderId)
                    {
                        orders[i] = order;
                        return;
                    }
                }
                orders.Add(order);
            }
        }

        private void CancelActiveOrders(List<Order> orders)
        {
            Order[] snapshot;
            lock (exitOrdersSync)
                snapshot = orders.ToArray();
            foreach (Order order in snapshot)
            {
                if (IsActiveOrder(order))
                    CancelOrder(order);
            }
        }

        private void ResetExitTracking()
        {
            lock (exitOrdersSync)
            {
                ResetStopFallback();
                takeProfitSubmitted = false;
                stopOrders.Clear();
                takeProfitOrders.Clear();
            }
        }

        protected override void OnBarUpdate()
        {
            if (IsStopFallbackActive())
                return;
			if (State != State.Realtime)
			    return;

            CheckEntryTimeout();

            // === End of session FLATTEN LOGIC ===
            if (ToTime(Time[0]) >= 235700 && ToTime(Time[0]) < 235800)
			{
				if (lastFlattenDate.Date != Time[0].Date)
				{
					lastFlattenDate = Time[0];
					Print($"[{Time[0]}] [{EntrySignalName}] ❌ End of session FLATTEN → all positions & orders cleared");

					if (Position.MarketPosition == MarketPosition.Long)
						ExitLong(FlattenName, EntrySignalName);

					if (longOrder != null &&
						(longOrder.OrderState == OrderState.Working ||
						 longOrder.OrderState == OrderState.Accepted))
						CancelOrder(longOrder);
				}
				return;
			}

            if (CurrentBar < BarsRequiredToTrade) return;
            if (State != State.Realtime) return;

			/// EXIT BLOCK
            // R:R target uses the value captured from the entry signal's time window
			if (Position.MarketPosition == MarketPosition.Long)
            {
                double targetPrice = Instrument.MasterInstrument.RoundToTickSize(entryPrice + (riskPerTrade * positionRiskReward));

				if (!takeProfitSubmitted && positionRiskReward > 0 && Close[0] >= targetPrice)
				{
					double exitLimitPrice = Instrument.MasterInstrument.RoundToTickSize(Close[0] + (ExitOffset * TickSize));

					Print($"[{Time[0]}] [{EntrySignalName}] {positionRiskReward}R reached: Bar Close={Close[0]}, Target={targetPrice}");
					ExitLongLimit(0, true, Position.Quantity, exitLimitPrice, TakeProfitName, EntrySignalName);
                    takeProfitSubmitted = true;
					Print($"[{Time[0]}] [{EntrySignalName}] Limit order submitted @ {exitLimitPrice} (target={targetPrice}, offset={ExitOffset} ticks, signal={TakeProfitName})");
				}
				return;
			}

            if (Position.MarketPosition != MarketPosition.Flat)
                return;

            if (IsEntryTimeoutCancellationPending())
                return;

            // 🔹 TRADE WINDOW (ENTRY ONLY)
            if (takeProfitSubmitted || stopOrders.Count > 0 || takeProfitOrders.Count > 0)
                ResetExitTracking();

            DateTime windowTime = GetSignalWindowTime();
            bool inWindow = IsTradeWindow(windowTime);

            if (inWindow != lastWindowState)
            {
                Print($"[{Time[0]}] [{EntrySignalName}] Trade window state changed -> {(inWindow ? "INSIDE" : "OUTSIDE")}");
                lastWindowState = inWindow;
            }

            if (!inWindow)
            {
                if (longOrder != null &&
                    (longOrder.OrderState == OrderState.Working || longOrder.OrderState == OrderState.Accepted))
                {
                    Print($"[{Time[0]}] [{EntrySignalName}] ⏱ Outside window → cancelling pending order @ {longOrder.StopPrice}");
                    CancelOrder(longOrder);
                }
                return;
            }

            // 🔹 Green candle logic
			/// ENTRY BLOCK
            if (Close[0] > Open[0])
			{
                // Filter only new entries; open-position exits are handled above.
                // Match MT5: a rejected green cancels the old pending entry;
                // a red/doji bar does not cancel it merely because of this filter.
                if (ExceedsMaxGreenRun())
                {
                    Print($"[{Time[0]}] [{EntrySignalName}] Green run exceeds MaxGreenRun={MaxGreenRun} - skipping entry");
                    if (IsActiveOrder(longOrder) &&
                        longOrder.OrderState != OrderState.CancelPending &&
                        longOrder.OrderState != OrderState.CancelSubmitted)
                        CancelOrder(longOrder);
                    return;
                }

                // PropFirm's 30% negative P&L limit, checked before this candle overwrites the
                // working entry's stop below. As with the green-run cap, a rejected green cancels
                // the old pending entry.
                double plannedLoss = (High[0] - Low[0]) * Instrument.MasterInstrument.PointValue * EntryQuantity;
                double maeLimit = GetMaeLimit();
                if (!(plannedLoss > 0 && plannedLoss <= maeLimit))
                {
                    Print($"[{Time[0]}] [{EntrySignalName}] Skipped candle: planned loss {plannedLoss:F2} exceeds or cannot be compared to 30% MAE limit {maeLimit:F2}.");
                    if (IsActiveOrder(longOrder) &&
                        longOrder.OrderState != OrderState.CancelPending &&
                        longOrder.OrderState != OrderState.CancelSubmitted)
                        CancelOrder(longOrder);
                    return;
                }

				entryPrice = High[0];
				pendingStopPrice = Low[0];
				riskPerTrade = entryPrice - pendingStopPrice;
                if (windowTime != Time[0])
                    Print($"[{Time[0]}] [{EntrySignalName}] Session-open signal: previous session's last candle "
                        + $"evaluated for the {windowTime:HH:mm} window");

				pendingRiskReward = GetWindowRiskReward(windowTime);
				Print($"[{Time[0]}] [{EntrySignalName}] Window R:R={pendingRiskReward}");

                if (pendingRiskReward <= 0)
                {
                    Print($"[{Time[0]}] [{EntrySignalName}] Window R:R is 0 - skipping entry");
                    return;
                }

				Print($"[{Time[0]}] [{EntrySignalName}] 🟢 Green candle detected -> evaluating entry");
				Print($"[{Time[0]}] [{EntrySignalName}] Entry={entryPrice} SL={pendingStopPrice} Risk={riskPerTrade}");

				double ask = GetCurrentAsk();
				// The bar after the signal has already started; its high is every trade
				// printed since. At a session open the ask can still be the previous
				// session's stale quote, but this bar's high is the new session's price.
				double nextBarHigh = GetNextBarHigh();

				if (ask >= entryPrice
					|| (!double.IsNaN(nextBarHigh) && nextBarHigh >= entryPrice))
				{
					Print($"[{Time[0]}] [{EntrySignalName}] ⚠️ Gap above entry → skipping stop placement "
						+ $"(entry={entryPrice}, ask={ask}, next bar high={nextBarHigh})");
					CancelExpiredEntry();
					return;
				}

				ResetExitTracking();
				longOrder = EnterLongStopLimit(0, true, EntryQuantity, entryPrice, entryPrice, EntrySignalName);
				Print($"[{Time[0]}] [{EntrySignalName}] Submitted BUY STOP-LIMIT @ {entryPrice}");
				if (longOrder != null)
				{
					entryOrderBar = CurrentBar;
					entryOrderBarTime = Time[0];
				}
			}

            CancelExpiredEntry();
        }

		/// STOP-LOSS ORDERS BLOCK
        protected override void OnExecutionUpdate(Execution execution, string executionId,
            double price, int quantity, MarketPosition marketPosition, string orderId, DateTime time)
        {
            RecordEntryTimeoutExecution(execution, quantity);
            RecordStopFallbackExecution(execution, quantity);
            if (IsStopFallbackActive())
                return;
            if (execution != null && execution.Order != null && execution.Order.Name == EntrySignalName)
            {
                takeProfitSubmitted = false;

                if (quantity > 0 && pendingRiskReward > 0)
                    positionRiskReward = pendingRiskReward;

                if (quantity > 0 && pendingStopPrice > 0)
                {
                    entryPrice = execution.Order.AverageFillPrice;

                    if (pendingStopPrice > 0)
                    {
                        riskPerTrade = entryPrice - pendingStopPrice;
                        double limitPrice = pendingStopPrice - TickSize;	// Can be used in ExitLongStopLimit (currently 2*pendingStopPrice instead)

                        Print($"[{time}] [{EntrySignalName}] 🚀 Entry FILLED at {entryPrice} - Submitting STOP-LIMIT immediately");
                        Print($"[{time}] [{EntrySignalName}]    Stop={pendingStopPrice}, Limit={limitPrice}, Risk={riskPerTrade}");

						ExitLongStopLimit(0, true, execution.Order.Filled, pendingStopPrice, pendingStopPrice, StopLossSignalName, EntrySignalName);
                    }
                }

                // Clear local reference once our own entry order is filled
                if (execution.Order.OrderState == OrderState.Filled)
                {
                    longOrder = null;
                }
            }
        }

        // Latched until restart once this strategy's exits are unsafe to send.
        private bool exitsHalted;

        // Output window AND NinjaTrader's log (Log tab and the log files), so exit-safety
        // events can be reconstructed from the log folder afterwards.
        private void Report(string message, LogLevel level)
        {
            Print(message);
            try { Log(message, level); }
            catch { }
        }

        private void HaltExits(string reason)
        {
            lock (exitOrdersSync)
            {
                if (exitsHalted)
                    return;
                exitsHalted = true;
            }
            // LogLevel.Alert also raises NinjaTrader's alert pop-up.
            Report($"[{Core.Globals.Now}] [{EntrySignalName}] ⛔ EXITS HALTED: {reason}. Check the account at "
                + "the broker now and protect or flatten the position there.", LogLevel.Alert);
        }

        // Exchange price limits reject a protective sell stop-limit whose limit price
        // lies beyond them ("price crossed low limit"), leaving the position with no
        // stop: observed 2026-11-06 on two live seats. A stop-market has no limit price
        // and was accepted, so the stop is re-sent as one at the same stop price. If
        // that is rejected too the position is exited at market, and if the market exit
        // fails the seat's exits halt with an operator alert. Each rejection is handled
        // once.
        private readonly HashSet<Order> handledProtectiveRejections = new HashSet<Order>();

        // A buy stop must sit above the last trade. When the market reaches the entry
        // level in the instant between the bar-close check and the order's arrival, the
        // broker rejects it ("buy order stop price must be above trade price"; observed
        // 2026-11-13). The signal is skipped, with no retry: a buy limit placed after the
        // market has passed the level tested worse than skipping (MT5_Redgreen_tester
        // docs/baseline/entry-rescue).
        private void HandleEntryRejection(Order order, string nativeError)
        {
            lock (exitOrdersSync)
                if (entryTimeoutOrder == order)
                    ResetEntryTimeoutTracking();
            if (ReferenceEquals(longOrder, order))
                longOrder = null;
            bool pastLevel = nativeError != null
                && nativeError.IndexOf("trade price", StringComparison.OrdinalIgnoreCase) >= 0;
            Report($"[{Core.Globals.Now}] [{EntrySignalName}] ⚠️ Entry @ {order.StopPrice} rejected by the broker"
                + (pastLevel ? ": the market traded at or above the entry level before the order arrived" : "")
                + $" (broker: '{nativeError}'). Signal skipped, no retry.", LogLevel.Warning);
        }

        private void HandleProtectiveRejection(Order order)
        {
            if (order == null || IsStopFallbackActive())
                return;
            lock (exitOrdersSync)
            {
                if (exitsHalted || !handledProtectiveRejections.Add(order))
                    return;
            }
            if (Position.MarketPosition != MarketPosition.Long || Position.Quantity <= 0)
                return;
            int quantity = Position.Quantity;
            DateTime now = Core.Globals.Now;

            if (order.Name == StopMarketName || order.Name == StopRejectExitName)
            {
                if (order.Name == StopRejectExitName)
                {
                    HaltExits("the protective stop and the market exit were both rejected; the position "
                        + "may have no stop");
                    return;
                }
                Report($"[{now}] [{EntrySignalName}] ⚠️ Protective stop-market @ {order.StopPrice} rejected too; "
                    + "exiting at market", LogLevel.Warning);
            }
            else if (order.Name == StopLossSignalName && order.StopPrice > 0)
            {
                Report($"[{now}] [{EntrySignalName}] ⚠️ Protective stop-limit @ {order.StopPrice} rejected; "
                    + "re-sending it as a stop-market at the same price", LogLevel.Warning);
                Order replacement = ExitLongStopMarket(0, true, quantity, order.StopPrice,
                    StopMarketName, EntrySignalName);
                if (replacement != null)
                {
                    TrackOrder(stopOrders, replacement);
                    return;
                }
                Report($"[{now}] [{EntrySignalName}] ⚠️ Stop-market API returned no order; exiting at market",
                    LogLevel.Warning);
            }
            else
                return;

            Order exit = ExitLong(0, quantity, StopRejectExitName, EntrySignalName);
            if (exit == null)
                HaltExits("the protective stop was rejected and the market exit returned no order; the "
                    + "position may have no stop");
        }

        protected override void OnOrderUpdate(Order order, double limitPrice, double stopPrice,
            int quantity, int filled, double averageFillPrice, OrderState orderState,
            DateTime time, ErrorCode error, string nativeError)
        {
            if (order == null)
                return;
            // Only track orders that belong to this instance
            if (order.Name == EntrySignalName)
            {
                TrackEntryTimeoutOrder(order, orderState, filled, quantity);
                lock (exitOrdersSync)
                    stopFallbackEntryOrder = order;
                longOrder = order;
                if (orderState == OrderState.Rejected)
                    HandleEntryRejection(order, nativeError);
            }
            else if (order.Name == StopLossSignalName || order.Name == StopMarketName)
            {
                TrackOrder(stopOrders, order);

                // A partial fill also confirms triggering if the price tick was missed.
                if (filled > 0 && filled < quantity)
                {
                    lock (exitOrdersSync)
                        if (stopTriggeredAt == Core.Globals.MinDate)
                            stopTriggeredAt = Core.Globals.Now;
                }

                if (orderState == OrderState.Filled)
                    CancelActiveOrders(takeProfitOrders);
            }
            else if (order.Name == TakeProfitName)
            {
                TrackOrder(takeProfitOrders, order);

                if (orderState == OrderState.Cancelled || orderState == OrderState.Rejected)
                    takeProfitSubmitted = false;

                if (orderState == OrderState.Filled)
                    CancelActiveOrders(stopOrders);
            }
            else if (order.Name == StopFallbackName)
            {
                lock (exitOrdersSync)
                    stopFallbackOrder = order;
                if (error != ErrorCode.NoError || orderState == OrderState.Rejected)
                    Print($"[{time}] [{EntrySignalName}] Stop timeout market order error: {error} {nativeError}");
            }
            else if (order.Name == StopRejectExitName)
            {
                if (orderState == OrderState.Filled)
                    CancelActiveOrders(takeProfitOrders);
            }

            if (orderState == OrderState.Rejected && (order.Name == StopLossSignalName
                || order.Name == StopMarketName || order.Name == StopRejectExitName))
                HandleProtectiveRejection(order);
        }
    }
}
