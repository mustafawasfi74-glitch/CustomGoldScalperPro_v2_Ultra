using System;
using System.Collections.Generic;
using System.Linq;
using cAlgo.API;
using cAlgo.API.Indicators;

namespace cAlgo.Robots
{
    [Robot(TimeZone = TimeZones.ArabicStandardTime, AccessRights = AccessRights.None)]
    public class CustomGoldScalperPro_v2_Ultra : Robot
    {
        [Parameter("Base Lots", DefaultValue = 0.01, MinValue = 0.01)] public double BaseLots { get; set; }
        [Parameter("Single Trade TP ($)", DefaultValue = 2.00)] public double SingleTP { get; set; }
        [Parameter("BreakEven Trigger ($)", DefaultValue = 1.00)] public double BreakEvenTrigger { get; set; }
        [Parameter("Reverse Loss Trigger ($)", DefaultValue = 2.00)] public double ReverseLossTrigger { get; set; }
        [Parameter("Pair Recovery TP ($)", DefaultValue = 0.50)] public double PairRecoveryTP { get; set; }
        [Parameter("Max Reverse Steps", DefaultValue = 3, MinValue = 1)] public int MaxReverseSteps { get; set; }
        [Parameter("Basket Lock & 5PM ($)", DefaultValue = 75.00)] public double BasketTarget75 { get; set; }
        [Parameter("Basket Trail Keep %", DefaultValue = 75.0)] public double BasketTrailKeepPct { get; set; }
        [Parameter("Consecutive Loss Limit", DefaultValue = 6)] public int LossLimit { get; set; }
        [Parameter("Cooldown Minutes", DefaultValue = 10)] public int CooldownMins { get; set; }
        [Parameter("Max Spread (Pips)", DefaultValue = 3.5)] public double MaxSpread { get; set; }
        [Parameter("Min ADX", DefaultValue = 16.0)] public double MinAdx { get; set; }
        [Parameter("Max Candle Spike (Pips)", DefaultValue = 45.0)] public double MaxCandleSpikePips { get; set; }
        [Parameter("Start Hour", DefaultValue = 3)] public int StartHour { get; set; }
        [Parameter("Stop New Trades Hour", DefaultValue = 17)] public int EndHour { get; set; }

        private ExponentialMovingAverage _emaF, _emaS, _ema5;
        private RelativeStrengthIndex _rsi;
        private DirectionalMovementSystem _adx;
        private AverageTrueRange _atr;
        private const string Pfx = "V2U_";
        private DateTime _lastT = DateTime.MinValue, _coolEnd = DateTime.MinValue;
        private int _seqLoss = 0;
        private double _peakNet = 0;
        private readonly HashSet<string> _sec = new HashSet<string>(), _rev = new HashSet<string>();

        protected override void OnStart()
        {
            var m5 = MarketData.GetBars(TimeFrame.Minute5);
            _emaF = Indicators.ExponentialMovingAverage(Bars.ClosePrices, 9);
            _emaS = Indicators.ExponentialMovingAverage(Bars.ClosePrices, 21);
            _ema5 = Indicators.ExponentialMovingAverage(m5.ClosePrices, 20);
            _rsi = Indicators.RelativeStrengthIndex(Bars.ClosePrices, 14);
            _adx = Indicators.DirectionalMovementSystem(14);
            _atr = Indicators.AverageTrueRange(14, MovingAverageType.Simple);
            Positions.Closed += e =>
            {
                var p = e.Position;
                if (string.IsNullOrEmpty(p.Label) || !p.Label.StartsWith(Pfx)) return;
                _sec.Remove(p.Id.ToString()); _rev.Remove(p.Id.ToString());
                if (p.NetProfit < -0.10) { if (++_seqLoss >= LossLimit) { _coolEnd = Time.AddMinutes(CooldownMins); _seqLoss = 0; } }
                else if (p.NetProfit > 0.10) _seqLoss = 0;
            };
        }

        protected override void OnTick()
        {
            var all = Positions.Where(p => !string.IsNullOrEmpty(p.Label) && p.Label.StartsWith(Pfx)).ToArray();
            if (all.Length == 0) _peakNet = 0; else Manage(all);
            if (Time.Hour < StartHour || Time.Hour >= EndHour || Time < _coolEnd) return;
            if ((Symbol.Spread / Symbol.PipSize) > MaxSpread) return;
            if (Math.Abs(Bars.ClosePrices.LastValue - Bars.OpenPrices.LastValue) / Symbol.PipSize > MaxCandleSpikePips) return;
            if (_atr.Result.LastValue / Symbol.PipSize < 1.0 || (Time - _lastT).TotalSeconds < 1 || _adx.ADX.LastValue < MinAdx) return;
            OpenTrade();
        }

        private void Manage(Position[] all)
        {
            double net = all.Sum(p => p.NetProfit);
            if (Time.Hour >= EndHour && net >= BasketTarget75) { CloseAll(all); return; }
            if (net > _peakNet) _peakNet = net;
            if (_peakNet >= BasketTarget75 && net <= _peakNet * (BasketTrailKeepPct / 100.0)) { CloseAll(all); return; }
            double pr = Symbol.Bid, ef = _emaF.Result.LastValue;
            var mains = all.Where(p => p.Label.EndsWith("_S0")).ToArray();
            if (mains.Length > 0 && net > 5.0 && ((mains[0].TradeType == TradeType.Buy && pr < ef) || (mains[0].TradeType == TradeType.Sell && pr > ef))) { CloseAll(all); return; }

            foreach (var ch in all.GroupBy(p => p.Label.Split('_')[1]))
            {
                var arr = ch.OrderBy(p => p.EntryTime).ToArray();
                if (arr.Length == 1)
                {
                    var p = arr[0]; string id = p.Id.ToString();
                    if (p.NetProfit >= SingleTP) { ClosePosition(p); continue; }
                    if (!_sec.Contains(id) && p.NetProfit >= BreakEvenTrigger)
                    {
                        ModifyPosition(p, p.TradeType == TradeType.Buy ? p.EntryPrice + 2 * Symbol.PipSize : p.EntryPrice - 2 * Symbol.PipSize, p.TakeProfit);
                        _sec.Add(id);
                    }
                    if (!_rev.Contains(id) && p.NetProfit <= -ReverseLossTrigger)
                        if (ExecuteMarketOrder(p.TradeType == TradeType.Buy ? TradeType.Sell : TradeType.Buy, SymbolName, p.VolumeInUnits, Pfx + ch.Key + "_S1").IsSuccessful) _rev.Add(id);
                }
                else
                {
                    if (arr.Sum(x => x.NetProfit) >= PairRecoveryTP) { foreach (var x in arr) ClosePosition(x); continue; }
                    var last = arr.Last(); string lid = last.Id.ToString(); int st = arr.Length - 1;
                    if (st < MaxReverseSteps && !_rev.Contains(lid) && last.NetProfit <= -ReverseLossTrigger)
                        if (ExecuteMarketOrder(last.TradeType == TradeType.Buy ? TradeType.Sell : TradeType.Buy, SymbolName, last.VolumeInUnits, Pfx + ch.Key + "_S" + (st + 1)).IsSuccessful) _rev.Add(lid);
                }
            }
        }

        private void OpenTrade()
        {
            double pr = Symbol.Bid, ef = _emaF.Result.LastValue, es = _emaS.Result.LastValue, e5 = _ema5.Result.LastValue, r = _rsi.Result.LastValue;
            string lbl = Pfx + Guid.NewGuid().ToString("N").Substring(0, 8) + "_S0";
            double vol = Symbol.QuantityToVolumeInUnits(BaseLots);
            if (pr > ef && ef > es && pr > e5 && r > 51 && r < 72 && ExecuteMarketOrder(TradeType.Buy, SymbolName, vol, lbl).IsSuccessful) _lastT = Time;
            else if (pr < ef && ef < es && pr < e5 && r < 49 && r > 28 && ExecuteMarketOrder(TradeType.Sell, SymbolName, vol, lbl).IsSuccessful) _lastT = Time;
        }

        private void CloseAll(Position[] all) { foreach (var p in all) ClosePosition(p); _peakNet = 0; }
    }
}
}
