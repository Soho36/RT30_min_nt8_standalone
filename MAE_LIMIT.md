# PropFirm 30% Negative P&L (MAE) Limit

Applied on 2026-12-03 to all four standalone strategies: RR `MaxRedRun`, GG
`MaxGreenRun` and their VWAP variants. ScriptVersion `2026.12.03` (VWAP
`2026.12.03-vwap.1`). The routed strategies in `Accounts_staggering\nt8` have had
the same check since 2026-12-02.

PropFirm legacy PA accounts may not carry an open loss above 30% of the start-of-day
profit, or above 30% of the trailing drawdown while that profit is below the
safety net (drawdown + $100):

```text
profit = start-of-day cash - starting balance
limit  = 30% x drawdown   while profit < drawdown + 100
limit  = 30% x profit     once profit >= drawdown + 100
```

That is $450 on a 25K account ($1,500 drawdown) and $750 on a 50K account
($2,500), until start-of-day profit reaches the safety net.

## Settings

Two properties under **Risk Management**:

| Property | 25K account | 50K account |
|---|---:|---:|
| Account starting balance | 25000 | 50000 |
| Account trailing drawdown | 1500 | 2500 |

Both default to 0, which means not set. Until both are set the strategy skips
every candle, and on entering realtime it raises an alert saying so. NinjaTrader
gives existing chart instances the defaults after the update, so set both on
every chart before enabling it. When set, the realtime start prints today's limit.

## Behaviour

On a signal candle the planned loss is candle range x point value x quantity. It
is checked after the red-run (green-run) cap and before the candle overwrites the
working entry's stop. A candle above the limit is skipped and cancels the old
pending entry, as a run-cap rejection does. The Output window shows
`Skipped candle: planned loss ... exceeds or cannot be compared to 30% MAE limit ...`.
With one MNQ that skips any candle over 225 points on a 25K account and over 375
points on a 50K account.

## Limits

- Start-of-day cash is NinjaTrader's `SodCashValue`. If it cannot be read, or
  reads 0 (seen on Rithmic), the drawdown is the basis. That is safe below the
  safety net and too strict above it.
- The account plan is not checked against the broker. A starting balance set too
  low makes the limit too large.
- The check uses the planned stop. Slippage beyond the stop can still break the
  rule.
- PropFirm's 50% tier is not applied.

## Verification and maintenance

- `verify_stop_timeout.ps1` passes. It runs the timeout scenarios, checks GG
  against RR through `gg_sync.py` and compiles the strategies against the
  installed NT8 assemblies.
- All four strategies also compile together with both routers, the routed
  strategies and `RTLSessionVWAP.cs`.
- GG is the RR->GG transform of RR, byte for byte.
- The VWAP files equal `MT5_Redgreen_tester\nt8_vwap\build_variants.py`'s output
  for the new sources, apart from the version. The generator still hardcodes
  `2026.11.13-vwap.1`: update it before regenerating.
