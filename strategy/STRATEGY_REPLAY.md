# 개별 전략 40개와 저장 시세 재생 결과

2026년 12월 12일 기준 로컬 DB에 저장된 시세로 [국내주식](stock/)과 [해외선물](ofuture/) 전략을 각각 독립 실행했다. 각 표에서 전략명은 소스, 자료는 연구 논문 또는 공개 매매 규칙으로 연결된다. 기존 main01~03은 비교에서 제외했다.

## 읽는 법

- 표의 각 칸은 **비용 차감 후 누적 수익률(%) / 완료된 왕복 거래 수**다. †는 마지막 포지션을 종가로 평가한 경우다. 미청산분의 미래 청산 비용은 포함하지 않았다. —는 거래가 없거나 준비할 봉이 부족한 경우다.
- 한 조합은 전략 하나를 종목 한 개와 봉 주기 하나에 적용한 결과다. 이익 조합 수는 개별 거래 승률이나 미래 수익 확률과 다르다.
- 각 전략은 단일 종목·계약의 시가·고가·저가·종가와 거래량으로 구현했다. 예를 들어 [52주 고점 연구](https://onlinelibrary.wiley.com/doi/10.1111/j.1540-6261.2004.00695.x)의 종목 간 비교는 고점 대비 비율로, [AQR의 시계열 모멘텀](https://www.aqr.com/insights/research/journal-article/demystifying-managed-futures)은 단일 월물의 세 기간 가격 변화로 바꿨다. 기술 지표 자료는 계산과 매매 아이디어의 근거다. 개별 임계값·손절·보유 한도와 조합의 성과는 이 구현에 한정된다.
- 같은 표본을 보며 후보를 골랐다. 초기 검증에서 10개 해외선물 조합에서 모두 손실이 발생한 Dual Thrust를 빼고 분산비 전략을 넣었다. 이후 최초 이력 조회에서도 거래량 0인 봉을 제외하고 최종 40개를 재실행했다. 별도의 표본 외 검증이나 실계좌 성과는 없다.

| 시장과 주기 | 조합 수 | 이익 | 손실 | 무거래 | 거래 후 손익 0 | 왕복 거래 합계 |
|---|---:|---:|---:|---:|---:|---:|
| 국내주식 일봉 | 80 | 40 | 38 | 2 | 0 | 1868 |
| 해외선물 일봉 | 80 | 17 | 36 | 27 | 0 | 303 |
| 해외선물 1분봉 | 40 | 0 | 40 | 0 | 0 | 7829 |
| 해외선물 5분봉 | 40 | 6 | 34 | 0 | 0 | 2025 |
| 해외선물 10분봉 | 40 | 18 | 22 | 0 | 0 | 1059 |

주식에서는 [52주 고점 접근](stock/high_proximity.cs)과 [추정 매입원가](stock/capital_overhang.cs)가 네 종목 모두에서 이익이었다. 해외선물 1분봉은 40개 조합 모두 손실이었다. 10분봉의 경우 40개 조합 중 18개에서 이익이 발생했다. 각 전략이 한 조합 이상에서 이익을 냈지만 모든 조합에서 이익을 낸 해외선물 전략은 없었다.

## 계산 조건

- 주식은 저장 일봉이 1,000개 이상인 4종목으로 각 2018-09-27부터 2026-12-04까지다. 초기 자본금은 종목별 1,000만원, 매수·매도 수수료 각 0.1%, 매도세 0.3%로 설정했다. 가용자금의 90% 한도에서 정수 주로 매수하고 변동성 관리 전략은 비중을 더 낮출 수 있다.
- 해외선물은 마스터와 거래량 양수 일봉이 40개 이상 있는 계약을 사용했다. 계약별 초기 자본은 결제통화 100,000단위, 최대 1계약이다. 편도 수수료는 결제통화 2단위, 슬리피지는 편도 1틱이며 월물별 틱 크기·틱 가치·증거금을 적용했다. 연속선물 연결이나 롤오버는 없다.
- 일봉의 거래량 양수 구간은 CUSZ26 2025-12-17~2026-12-04(244봉), LHCZ26 2026-01-08~12-01(65봉), LSCZ26 2026-01-06~12-07(128봉), MCAZ26 2026-09-01~12-08(45봉)이다. 휴장·무거래 구간을 포함한 달력상 보유 기간은 달라질 수 있다.
- 분봉은 원본 주기별 500봉 이상인 CUSZ26(2026-11-16~12-04), MCAZ26(2026-12-01~12-08)을 사용했다. 5분봉은 1분봉에서 집계했다. 이 기간은 짧고 일봉 표본과 겹친다. 같은 전략에서도 주기를 바꾸면 신호의 시간 범위와 비용 부담이 달라진다.
- 시뮬레이터의 기본 비용을 사용했다. 실제 계좌 비용과 다를 수 있다. 봉 마감 후 신호를 내고 다음 거래 가능 봉 시가에 체결한다. 손절선 도달 시에도 같은 규칙이 적용되므로 그 가격으로 체결된다는 보장은 없다. 종목마다 표본 길이와 준비 기간이 다르며 수익률은 연율화하지 않았다.

## 실행과 재검증

개별 전략은 [SignalWindow](../Services/SignalWindow.cs)를 사용한다. 앱을 다시 빌드한 뒤 실행하면 상세 화면에서 파일명을 선택할 수 있다. 실시간 틱은 당일봉을 갱신하므로 봉 마감 전에 신호가 나올 수 있다. 가상 포지션은 프로세스 내 Context에 유지하며 실제 잔고와 동기화하지 않는다. 자동주문 카탈로그에는 등록하지 않았다.

Visual Studio MSBuild로 `tests/Mcp/MarketRead.Tests.csproj`를 Debug 빌드한 다음, 저장소 루트에서 아래 검증 명령을 실행한다. DB 인자를 생략하면 Roslyn 컴파일, 합성 봉 및 메모리 DB 테스트만 실행한다. DB를 지정하면 [검증 코드](../tests/Mcp/SignalStrategyChecks.cs)가 읽기 전용으로 열어 앱의 두 시뮬레이터를 실행한다. 출력의 REPLAY 행은 파일명, 종목, 주기(일봉 0), 왕복 거래 수, 수익률(소수), 미청산 여부 순서다. 저장 데이터가 갱신되면 표본과 결과도 달라진다.

```powershell
& '.\tests\Mcp\bin\Debug\net9.0-windows\MarketRead.Tests.exe' --signal-strategies '.\bin\Debug\net9.0-windows\dumbtrader.db'
```

## 국내주식 일봉

| 전략 | 000660 | 000720 | 005930 | 067370 |
|---|---:|---:|---:|---:|
| [거래량을 동반한 이탈 갭 지속](stock/breakaway_gap.cs) [자료](https://chartschool.stockcharts.com/table-of-contents/chart-analysis/gaps-and-gap-analysis) | +126.37 / 12 | -3.61 / 8 | +43.56 / 17 | -40.45 / 6 |
| [하락 추세의 강세 장악형 반전](stock/bullish_engulfing.cs) [자료](https://chartschool.stockcharts.com/table-of-contents/chart-analysis/candlestick-charts/candlestick-bullish-reversal-patterns) | +1.82 / 19 | -22.79 / 11 | -2.72 / 13 | -22.35 / 23 |
| [Heston·Sadka 같은 달의 계절성 · 최근 3개년 독립 집계](stock/calendar_memory.cs) [자료](https://www.cambridge.org/core/journals/journal-of-financial-and-quantitative-analysis/article/seasonality-in-the-cross-section-of-stock-returns-the-international-evidence/449422A711AB698236AD46F6BA7414D6) | -13.68 / 15† | +16.69 / 12 | -40.87 / 11† | -18.12 / 17 |
| [Grinblatt·Han 처분효과 · 잔존 매입원가를 거래량으로 추정](stock/capital_overhang.cs) [자료](https://www.nber.org/papers/w8734) | +146.22 / 30 | +6.83 / 21 | +51.82 / 28 | +47.18 / 23 |
| [Chaikin Money Flow · 횡보 중 매집 전환](stock/chaikin_accumulation.cs) [자료](https://chartschool.stockcharts.com/table-of-contents/technical-indicators-and-overlays/technical-indicators/chaikin-money-flow-cmf) | -8.40 / 18 | +8.96 / 12 | -2.92 / 21 | -55.22 / 23 |
| [Frog in the Pan · 작은 상승이 누적되는 종목](stock/continuous_momentum.cs) [자료](https://papers.ssrn.com/sol3/papers.cfm?abstract_id=2370931) | +134.24 / 15 | +23.38 / 5 | +235.24 / 20 | -20.70 / 4 |
| [Lo·Mamaysky·Wang 이중 바닥 · 구간 최저점으로 패턴 근사](stock/double_bottom.cs) [자료](https://stuff.mit.edu/people/wangj/pap/LoMamayskyWang00.pdf) | +22.18 / 6 | -11.97 / 5 | +9.77 / 6 | +98.46 / 5 |
| [대량 거래일 기준 앵커 VWAP 회복](stock/event_vwap.cs) [자료](https://chartschool.stockcharts.com/table-of-contents/technical-indicators-and-overlays/technical-overlays/anchored-vwap) | +45.31 / 79† | -20.54 / 93† | +38.50 / 76 | -33.49 / 70† |
| [George·Hwang 52주 고점 접근 모멘텀](stock/high_proximity.cs) [자료](https://onlinelibrary.wiley.com/doi/10.1111/j.1540-6261.2004.00695.x) | +357.40 / 23 | +135.42 / 13 | +214.23 / 15 | +17.82 / 5 |
| [De Bondt·Thaler 장기 과잉반응 · 낙폭 과대 이후 회복](stock/long_reversal.cs) [자료](https://onlinelibrary.wiley.com/doi/10.1111/j.1540-6261.1985.tb05004.x) | — | +25.87 / 8 | — | -34.15 / 11 |
| [Bali 외 MAX 효과 · 급등 의존도가 낮은 상승 종목](stock/lottery_avoidance.cs) [자료](https://papers.ssrn.com/sol3/papers.cfm?abstract_id=1262416) | +4.35 / 17 | +13.60 / 10 | -2.03 / 22 | +103.45 / 18† |
| [Novy-Marx 중간 시차 모멘텀 · 과거 강세 뒤 횡보](stock/momentum_echo.cs) [자료](https://www.sciencedirect.com/science/article/pii/S0304405X11001152) | -5.70 / 7 | +14.93 / 4 | +19.18 / 10 | -7.08 / 1 |
| [Lee·Swaminathan 초기 승자 · 거래회전율을 거래량 비율로 근사](stock/quiet_winner.cs) [자료](https://www.lsvasset.com/pdf/research-papers/Price-Momentum-Trad-Vol-2000.pdf) | +86.68 / 16 | +59.06 / 17 | +1.33 / 18 | -2.11 / 22 |
| [Lou 외 · 장중 매수 우세와 야간 약세의 분리](stock/session_tug.cs) [자료](https://personal.lse.ac.uk/polk/research/TugOfWar.pdf) | -17.81 / 20 | +82.91 / 12 | -10.06 / 14 | -13.12 / 24 |
| [대칭 삼각형 · 고점 하락과 저점 상승 뒤 거래량 회복](stock/triangle_release.cs) [자료](https://chartschool.stockcharts.com/table-of-contents/chart-analysis/chart-patterns/symmetrical-triangle) | -5.68 / 1 | -1.62 / 1 | -5.60 / 1 | +46.37 / 2 |
| [McConnell·Xu 월말·월초 효과 · 거래일을 달력으로 근사](stock/turn_of_month.cs) [자료](https://rpc.cfainstitute.org/research/financial-analysts-journal/2008/equity-returns-at-the-turn-of-the-month) | -9.76 / 84 | -54.22 / 83 | -37.92 / 91 | +18.58 / 64 |
| [Moreira·Muir 변동성 관리 · 자기 과거 분산으로 주식 비중 결정](stock/volatility_budget.cs) [자료](https://www.nber.org/papers/w22208) | +7.26 / 46 | -13.00 / 58 | +30.31 / 46 | -9.61 / 41 |
| [Gervais 외 · 이례적 거래량에 따른 관심 증가](stock/volume_premium.cs) [자료](https://scholars.duke.edu/publication/773086) | -36.47 / 53† | -80.03 / 53 | +48.58 / 74 | +9.95 / 58 |
| [Kudryavtsev 거래량 동반 급락 반전](stock/volume_shock.cs) [자료](https://ea.ekof.bg.ac.rs/index.php/economicannals/article/view/279) | +37.76 / 5 | -17.80 / 6 | +14.10 / 1 | -4.62 / 12 |
| [Wyckoff 스프링 · 저거래량 지지선 이탈 후 복귀](stock/wyckoff_spring.cs) [자료](https://chartschool.stockcharts.com/table-of-contents/market-analysis/wyckoff-analysis-articles/the-wyckoff-method-a-tutorial) | -2.53 / 10 | -23.06 / 22 | +6.86 / 16 | -16.67 / 9 |

## 해외선물 일봉

| 전략 | CUSZ26 | LHCZ26 | LSCZ26 | MCAZ26 |
|---|---:|---:|---:|---:|
| [Kaufman 적응형 이동평균 · 경로 효율 급상승](ofuture/adaptive_efficiency.cs) [자료](https://chartschool.stockcharts.com/table-of-contents/technical-indicators-and-overlays/technical-overlays/kaufmans-adaptive-moving-average-kama) | -2.268 / 7 | — | -0.126 / 4 | — |
| [Lambert CCI · 장기 추세 안에서 단기 과열 해소](ofuture/cci_correction.cs) [자료](https://chartschool.stockcharts.com/table-of-contents/trading-strategies-and-models/trading-strategies/cci-correction) | -0.118 / 12 | — | -0.453 / 7 | — |
| [일목균형표 · 과거에 형성된 구름과 전환선 교차](ofuture/cloud_cross.cs) [자료](https://chartschool.stockcharts.com/table-of-contents/trading-strategies-and-models/trading-strategies/ichimoku-cloud-trading-strategies) | +0.526 / 1 | — | +0.026 / 1 | — |
| [Adam Grimes 돌파 실패 · 극단 갱신 다음 봉의 반전](ofuture/failed_break.cs) [자료](https://www.adamhgrimes.com/fundamental-trading-patterns/) | -3.010 / 10 | -0.034 / 1 | +0.295 / 5 | -0.584 / 1 |
| [Elder Force Index · 거래량과 가격 변화의 역행](ofuture/force_pullback.cs) [자료](https://chartschool.stockcharts.com/table-of-contents/technical-indicators-and-overlays/technical-indicators/force-index) | +6.350 / 32† | -0.066 / 1† | -0.199 / 11 | — |
| [보통 갭 메우기 · 전봉 범위 밖 시가의 되돌림](ofuture/gap_fill.cs) [자료](https://chartschool.stockcharts.com/table-of-contents/chart-analysis/gaps-and-gap-analysis) | +0.952 / 2 | -0.090 / 2† | -0.211 / 9 | — |
| [AQR 시계열 모멘텀 · 세 기간의 방향 일치](ofuture/horizon_consensus.cs) [자료](https://www.aqr.com/insights/research/journal-article/demystifying-managed-futures) | +3.662 / 7 | — | — | — |
| [Dorsey Mass Index · 변동폭 팽창 후 수축 반전](ofuture/mass_reversal.cs) [자료](https://chartschool.stockcharts.com/table-of-contents/technical-indicators-and-overlays/technical-indicators/mass-index) | — | — | — | — |
| [Crabel NR7 · 최저 변동폭 이후 방향 탐색](ofuture/nr7_expansion.cs) [자료](https://chartschool.stockcharts.com/table-of-contents/trading-strategies-and-models/trading-strategies/narrow-range-day-nr7) | -8.110 / 15 | +0.058 / 3 | -0.073 / 4† | -1.030 / 2† |
| [Granville OBV와 종가의 방향 불일치](ofuture/obv_divergence.cs) [자료](https://chartschool.stockcharts.com/table-of-contents/technical-indicators-and-overlays/technical-indicators/on-balance-volume-obv) | +0.930 / 5 | -0.169 / 1 | +0.085 / 5 | — |
| [Wilder Parabolic SAR 가속 반전](ofuture/parabolic_turn.cs) [자료](https://chartschool.stockcharts.com/table-of-contents/technical-indicators-and-overlays/technical-overlays/parabolic-sar) | -7.554 / 8† | +0.048 / 0† | -0.333 / 4† | — |
| [피벗 S1·R1 돌파 실패 후 중심 회귀](ofuture/pivot_rejection.cs) [자료](https://chartschool.stockcharts.com/table-of-contents/technical-indicators-and-overlays/technical-overlays/pivot-points) | -1.036 / 39 | -0.124 / 3† | -0.173 / 7 | +2.346 / 6 |
| [Wilder RSI 실패 스윙 · 가격과 독립적인 지표 고저점 패턴](ofuture/rsi_failure_swing.cs) [자료](https://chartschool.stockcharts.com/table-of-contents/technical-indicators-and-overlays/technical-indicators/relative-strength-index-rsi) | -4.508 / 4† | — | -0.019 / 1 | — |
| [Baz 외 변동성 표준화 MACD · 과도한 이격 시 노출 축소](ofuture/scaled_macd.cs) [자료](https://arxiv.org/abs/1904.04912) | -4.514 / 6 | — | -0.109 / 1 | — |
| [Fernandez-Perez 외 · 상품선물 왜도 프리미엄](ofuture/skew_premium.cs) [자료](https://www.sciencedirect.com/science/article/pii/S0378426617301504) | -1.606 / 1† | -0.102 / 0† | +0.029 / 4 | — |
| [선형 추세 기울기 t값 · 추세 강도와 잔차를 함께 평가](ofuture/slope_significance.cs) [자료](https://arxiv.org/abs/1904.04912) | -1.782 / 8 | +0.146 / 1 | -0.241 / 4 | -3.404 / 1 |
| [Stochastic Pop and Drop · 저추세 구간의 모멘텀 점프](ofuture/stochastic_pop.cs) [자료](https://chartschool.stockcharts.com/table-of-contents/trading-strategies-and-models/trading-strategies/stochastic-pop-and-drop) | +3.174 / 4 | — | -0.054 / 1 | — |
| [Lo·MacKinlay 분산비 · 추세 지속과 평균회귀 구분](ofuture/variance_ratio.cs) [자료](https://www.nber.org/papers/w2168) | -0.376 / 14 | — | +0.036 / 1 | — |
| [가격대별 거래량 · 최대 매물대 이탈 추종](ofuture/volume_node.cs) [자료](https://chartschool.stockcharts.com/table-of-contents/technical-indicators-and-overlays/technical-overlays/volume-by-price) | +10.316 / 16 | +0.014 / 1† | -0.291 / 6† | — |
| [Vortex 고저점 교차 이동 거리로 추세 회전 포착](ofuture/vortex_rotation.cs) [자료](https://chartschool.stockcharts.com/table-of-contents/technical-indicators-and-overlays/technical-indicators/vortex-indicator) | -0.802 / 8 | -0.138 / 2 | -0.287 / 3 | -1.694 / 1 |

## 해외선물 분봉

| 전략 | CUSZ26 1분 | CUSZ26 5분 | CUSZ26 10분 | MCAZ26 1분 | MCAZ26 5분 | MCAZ26 10분 |
|---|---:|---:|---:|---:|---:|---:|
| [Kaufman 적응형 이동평균](ofuture/adaptive_efficiency.cs) | -6.490 / 300 | +0.668 / 70† | +1.832 / 34† | -2.410 / 152† | -2.104 / 48† | +0.069 / 21† |
| [Lambert CCI](ofuture/cci_correction.cs) | -7.442 / 363 | -0.616 / 69 | -0.448 / 37 | -2.680 / 175 | -0.126 / 46† | +0.141 / 21 |
| [일목균형표](ofuture/cloud_cross.cs) | -2.360 / 125 | +0.530 / 22† | -0.728 / 12 | -0.452 / 58 | -0.719 / 11 | -0.372 / 8 |
| [Adam Grimes 돌파 실패](ofuture/failed_break.cs) | -3.052 / 93 | -0.676 / 24 | -0.358 / 19† | -1.033 / 77 | -0.758 / 27 | -0.238 / 17 |
| [Elder Force Index](ofuture/force_pullback.cs) | -20.518 / 872 | -4.116 / 209 | -3.406 / 104 | -4.981 / 426† | -2.458 / 122 | -0.290 / 60 |
| [보통 갭 메우기](ofuture/gap_fill.cs) | -0.858 / 32 | -0.418 / 9† | -0.582 / 8 | -0.177 / 38 | -0.536 / 24 | -0.410 / 15 |
| [AQR 시계열 모멘텀](ofuture/horizon_consensus.cs) | -6.558 / 359† | -0.772 / 80† | -0.158 / 39† | -3.283 / 189† | -1.530 / 57† | +0.091 / 23† |
| [Dorsey Mass Index](ofuture/mass_reversal.cs) | -1.466 / 54 | -0.702 / 15† | -0.618 / 7 | -0.345 / 30 | -0.305 / 15 | +0.271 / 6 |
| [Crabel NR7](ofuture/nr7_expansion.cs) | -4.832 / 248 | -2.428 / 82 | -2.082 / 53 | -1.921 / 129 | -0.503 / 52 | -0.116 / 39 |
| [Granville OBV와 종가의 방향 불일치](ofuture/obv_divergence.cs) | -1.478 / 62 | -0.752 / 18 | +0.126 / 6 | -1.362 / 53 | -0.235 / 15 | +0.046 / 11 |
| [Wilder Parabolic SAR 가속 반전](ofuture/parabolic_turn.cs) | -6.460 / 252† | +0.794 / 51† | +0.878 / 25† | -1.824 / 131 | -0.599 / 38† | -0.628 / 17 |
| [피벗 S1·R1 돌파 실패 후 중심 회귀](ofuture/pivot_rejection.cs) | -13.546 / 534 | -4.086 / 196† | -3.512 / 100† | -3.373 / 247 | -1.646 / 74 | -0.925 / 40 |
| [Wilder RSI 실패 스윙](ofuture/rsi_failure_swing.cs) | -1.896 / 69 | -0.640 / 25 | +0.074 / 9 | -0.836 / 54 | -0.189 / 16 | -0.240 / 10 |
| [Baz 외 변동성 표준화 MACD](ofuture/scaled_macd.cs) | -3.436 / 264 | +1.056 / 53† | +0.532 / 29† | -2.291 / 126† | +0.266 / 33† | +0.010 / 17† |
| [상품선물 왜도](ofuture/skew_premium.cs) | -3.994 / 118† | -0.570 / 35 | +0.178 / 25† | -1.864 / 116 | -0.115 / 30 | +0.595 / 22† |
| [선형 추세 기울기 t값](ofuture/slope_significance.cs) | -2.756 / 229 | +0.020 / 47† | +1.516 / 23† | -3.346 / 116† | -1.263 / 34† | +0.164 / 16† |
| [Stochastic Pop and Drop](ofuture/stochastic_pop.cs) | -2.094 / 136 | -0.248 / 17 | -1.096 / 9 | -0.450 / 55 | -0.403 / 12 | -0.087 / 8 |
| [Lo·MacKinlay 분산비](ofuture/variance_ratio.cs) | -7.094 / 336 | -0.724 / 71 | -1.244 / 46 | -2.385 / 137† | -0.466 / 39 | -0.272 / 18 |
| [가격대별 거래량](ofuture/volume_node.cs) | -10.972 / 420† | -0.224 / 83† | +1.096 / 28† | -2.482 / 163 | -1.569 / 46 | -0.703 / 22 |
| [Vortex 고저점 교차 이동 거리로 추세 회전 포착](ofuture/vortex_rotation.cs) | -9.642 / 353 | -0.344 / 71 | +0.634 / 29 | -1.232 / 138 | -1.271 / 39 | +0.196 / 26 |
