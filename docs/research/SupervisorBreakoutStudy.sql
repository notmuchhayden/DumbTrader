-- 저장된 해외선물 10분봉용 읽기 전용 SQLite 분석.
-- 돌파 전략의 가격·거래량 조건만 재현한다. 각 신호를 독립 관측하며 보유 기간은 겹칠 수 있다.
-- 1 ATR은 신호 직전 14봉의 평균 진폭(True Range)이다. 거래일·계약을 이어 붙이지 않는다.
WITH bars AS (
    SELECT Symbol, TradeDate, TradeTime, Open, High, Low, Close, Volume,
           60 * CAST(substr(TradeTime, 1, 2) AS INTEGER) + CAST(substr(TradeTime, 3, 2) AS INTEGER) AS minute
    FROM OFutureMinuteBars
    WHERE IntervalMinutes = 10 AND Low > 0 AND Low <= Open AND Open <= High
      AND Low <= Close AND Close <= High AND Volume >= 0
), changes AS (
    SELECT *, lag(Close) OVER w AS prev_close, lag(minute) OVER w AS prev_minute
    FROM bars WINDOW w AS (PARTITION BY Symbol, TradeDate ORDER BY TradeTime)
), segments AS (
    SELECT *, sum(CASE WHEN minute - prev_minute = 10 THEN 0 ELSE 1 END) OVER w AS segment,
           max(High - Low, abs(High - prev_close), abs(Low - prev_close)) AS true_range
    FROM changes WINDOW w AS (PARTITION BY Symbol, TradeDate ORDER BY TradeTime)
), features AS (
    SELECT *, count(*) OVER prior20 AS n, max(High) OVER prior20 AS upper, min(Low) OVER prior20 AS lower,
           avg(Volume) OVER prior20 AS avg_vol, avg(true_range) OVER prior14 AS atr,
           lead(Open, 1) OVER w AS entry_open, lead(Close, 3) OVER w AS exit_close
    FROM segments
    WINDOW w AS (PARTITION BY Symbol, TradeDate, segment ORDER BY TradeTime),
           prior20 AS (w ROWS BETWEEN 20 PRECEDING AND 1 PRECEDING),
           prior14 AS (w ROWS BETWEEN 14 PRECEDING AND 1 PRECEDING)
), signals AS (
    SELECT f.*, m.TickSize, Close - upper <= atr AND atr > 0 AS near_high,
           CASE WHEN upper > lower THEN round((Close - lower) / (upper - lower), 3) ELSE 0.5 END AS range_position
    FROM features AS f LEFT JOIN OFutureMasterContracts AS m ON m.Symbol = f.Symbol
    WHERE n = 20 AND Close > upper AND Close >= Open AND Close <= upper * 1.06 AND Volume >= avg_vol
), cohorts AS (
    SELECT 'all' AS cohort, * FROM signals
    UNION ALL SELECT 'within_1_ATR', * FROM signals WHERE near_high = 1
)
SELECT cohort, (SELECT count(*) FROM features WHERE n = 20) AS eligible_windows,
       count(*) AS price_volume_signals, count(DISTINCT Symbol) AS contracts, count(DISTINCT TradeDate) AS dates,
       sum(range_position > 0.95) AS above_prompt_threshold,
       count(exit_close) AS observed_outcomes, sum(exit_close > entry_open) AS gross_wins,
       round(100.0 * avg(CASE WHEN exit_close IS NOT NULL THEN (exit_close / entry_open - 1) END), 4) AS mean_gross_pct,
       sum(exit_close IS NOT NULL AND TickSize > 0) AS outcomes_with_tick_size,
       sum(CASE WHEN exit_close IS NOT NULL AND TickSize > 0
                THEN round((exit_close - entry_open) / TickSize, 6) > 2 END) AS wins_after_two_ticks
FROM cohorts GROUP BY cohort ORDER BY cohort;
