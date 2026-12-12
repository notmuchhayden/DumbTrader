# AI 운용 신규 전략 20개 검증 기록

2026-12-12에 로컬 DB에 저장된 자료로 실행했다. [카탈로그](catalog.json)에 등록한 신규 20개를 각각 평가했다. 모든 전략과 시장의 조합에서 주문 방향, 손절가, 보유 시 청산과 거래 제한을 모의 입력으로 확인했다. **실제 계좌 수익성과 AI의 종목·전략 선택 성과는 검증되지 않았다.**

- 권장 분봉으로 평가한 해외선물 38개 조합 중 기본 비용에서 11개, 비용을 두 배로 높이면 7개가 흑자였다. 두 계약에서 모두 흑자인 전략은 없었다.
- 주식은 저장된 분봉이 하루치여서 56개 조합 모두 진입 신호가 없었다. 일봉 결과는 아래에 따로 기록했다.
- 첫 재생을 확인한 후 `inventory-overhang`의 매입원가 이격, `volatility-budget`의 추세 확인과 청산, `spring-test`·`failed-auction`·`gap-exhaustion`의 목표가 대비 손절폭 조건을 조정했다. 아래 표는 같은 자료를 다시 재생한 결과다. 미사용 기간과 신규 종목으로 표본 외 검증이 필요하다.

## 구현과 참고 자료

기존 14개에 주식·해외선물 공통 롱 13개, 주식 전용 롱 1개, 해외선물 전용 롱 1개와 숏 5개를 추가했다. 전략명을 누르면 진입·청산과 보호 조건을 볼 수 있다. 원문의 연구 가설이나 지표를 완성봉 OHLCV에 맞게 변형했다. 기간, 필터, 손절, 비중은 이 구현에서 정한 값이다. 예컨대 매입원가는 거래량으로 추정했고, 선물 왜도는 단일 계약의 수익률로 계산했다. 논문의 포트폴리오 수익률을 그대로 적용할 수 없다.

| 전략 | 대상 | 주기 | 판단 근거 | 참고 자료 |
|---|---|---:|---|---|
| [분산된 상승 모멘텀](DriftBreadth.cs) | 공통 롱 | 10분 | 완만한 상승 | [Frog in the Pan](https://papers.ssrn.com/sol3/papers.cfm?abstract_id=2370931) |
| [추정 매입원가 이익 전환](InventoryOverhang.cs) | 주식 롱 | 5분 | 매물 부담 완화 | [Grinblatt·Han의 처분 효과](https://www.nber.org/papers/w8734) |
| [위험 축소 후 추세 재개](VolatilityBudget.cs) | 공통 롱 | 10분 | 변동성 안정 | [Moreira·Muir의 변동성 관리](https://www.nber.org/papers/w22208) |
| [선물 음의 왜도 정상화](DownsideSkew.cs) | 해외선물 롱 | 10분 | 급락 후 반등 | [상품선물 왜도 연구](https://www.sciencedirect.com/science/article/pii/S0378426617301504) |
| [선물 분산비 과열 되돌림](VarianceFade.cs) | 해외선물 숏 | 5분 | 반전 우세 횡보 | [Lo·MacKinlay의 분산비 검정](https://www.nber.org/papers/t0066) |
| [저거래량 스프링 재확인](SpringTest.cs) | 공통 롱 | 5분 | 횡보 하단 회복 | [와이코프 스프링](https://chartschool.stockcharts.com/table-of-contents/market-analysis/wyckoff-analysis-articles/the-wyckoff-method-a-tutorial) |
| [이중 바닥 목선 돌파](DoubleBottom.cs) | 공통 롱 | 10분 | 바닥 반전 돌파 | [Lo·Mamaysky·Wang의 패턴 연구](https://www.nber.org/papers/w7613) |
| [약세 뒤 강세 장악형](EngulfingTurn.cs) | 공통 롱 | 5분 | 하락 말기 반전 | [강세 반전 캔들](https://chartschool.stockcharts.com/table-of-contents/chart-analysis/candlestick-charts/candlestick-bullish-reversal-patterns) |
| [해외선물 상단 돌파 실패](FailedAuction.cs) | 해외선물 숏 | 5분 | 저항선 복귀 | [Grimes의 돌파 실패](https://www.adamhgrimes.com/failure-test-2/) |
| [해외선물 소진 갭 반락](GapExhaustion.cs) | 해외선물 숏 | 10분 | 급등 후 소진 | [소진 갭](https://chartschool.stockcharts.com/table-of-contents/chart-analysis/gaps-and-gap-analysis) |
| [회귀 기울기 추세 매수](RegressionTrend.cs) | 공통 롱 | 10분 | 안정적 상승 | [시계열 모멘텀 회귀 신호](https://www.cmegroup.com/content/dam/cmegroup/education/files/improving-time-series-momentum-strategies.pdf) |
| [경로 효율 전환 매수](PathEfficiency.cs) | 공통 롱 | 10분 | 횡보 후 상승 | [카우프만 적응 이동평균](https://chartschool.stockcharts.com/table-of-contents/technical-indicators-and-overlays/technical-overlays/kaufmans-adaptive-moving-average-kama) |
| [방향성 강도 확대 매수](DirectionalStrength.cs) | 공통 롱 | 10분 | 상승 가속 | [와일더 ADX](https://chartschool.stockcharts.com/table-of-contents/technical-indicators-and-overlays/technical-indicators/average-directional-index-adx) |
| [아룬 하락 전환 매도](AroonTransition.cs) | 해외선물 숏 | 10분 | 저점 갱신 | [Aroon](https://chartschool.stockcharts.com/table-of-contents/technical-indicators-and-overlays/technical-indicators/aroon) |
| [표준화 MACD 하락 가속 매도](ScaledMacd.cs) | 해외선물 숏 | 10분 | 하락 가속 | [변동성으로 조정한 MACD](https://arxiv.org/pdf/1904.04912#page=4) |
| [차이킨 매집 전환](ChaikinPressure.cs) | 공통 롱 | 10분 | 횡보 후 매수 우위 | [Chaikin Money Flow](https://chartschool.stockcharts.com/table-of-contents/technical-indicators-and-overlays/technical-indicators/chaikin-money-flow-cmf) |
| [OBV 강세 괴리 반전](ObvDisagreement.cs) | 공통 롱 | 10분 | 조정 중 수급 개선 | [On-Balance Volume](https://chartschool.stockcharts.com/table-of-contents/technical-indicators-and-overlays/technical-indicators/on-balance-volume-obv) |
| [최대 거래 가격대 상향 이탈](VolumeNode.cs) | 공통 롱 | 10분 | 매물대 돌파 | [Volume by Price](https://chartschool.stockcharts.com/table-of-contents/technical-indicators-and-overlays/technical-overlays/volume-by-price) |
| [엘더 강도지수 재가속](ForceRecovery.cs) | 공통 롱 | 5분 | 상승 추세 내 매도세 진정 | [Elder Force Index](https://chartschool.stockcharts.com/table-of-contents/technical-indicators-and-overlays/technical-indicators/force-index) |
| [저거래량 초기 상승 추세](QuietAdvance.cs) | 공통 롱 | 10분 | 과열 전 완만한 상승 | [Lee·Swaminathan의 가격 모멘텀과 거래량](https://www.lsvasset.com/pdf/research-papers/Price-Momentum-Trad-Vol-2000.pdf) |

## 1. 카탈로그의 5분봉·10분봉 재생

[SupervisorLabReplay](../../Services/MarketSupervisor/SupervisorLabReplay.cs)의 필터 없는 기준 전략을 한 기간으로 실행했다. `forward: true`는 저장 구간을 분할하지 않기 위한 옵션이다. 실시간 관찰이나 독립 검증 기간은 없었다.

- 저장된 완성봉을 사용했다. 주식은 분봉이 있는 전 종목, 선물은 호가 단위·틱 가치·증거금이 유효하고 1분봉이 500개 이상인 계약을 포함했다. 날짜는 UTC 기준이다. 거래가 빠진 구간이 있을 수 있다.
- 20봉을 먼저 읽고 전략별 최소 봉수 조건을 적용했다. 호가 이력은 입력하지 않았다. 수량은 1주 또는 1계약이다. 신호 다음 봉에서 지정가에 도달해야 체결되며 시가가 유리하면 시가를 적용한다. 고정·추적 손절은 종가로 판정하고 다음 봉에서 청산 체결을 확인한다. 장중 급변이나 호가 잔량은 반영하지 못한다.
- 프로젝트 기본 비용으로 주식은 매매 수수료 각 0.1%와 매도세 0.3%, 선물은 매수·매도 각각 결제통화 2단위와 슬리피지 1틱을 적용했다. 비용 2배 열은 같은 체결에 두 배의 비용을 차감했다.

| 종목 | 저장 기간 | 5분봉 | 10분봉 |
|---|---|---:|---:|
| 000660 | 2026-12-04 | 32 | 15 |
| 000720 | 2026-12-04 | 30 | 13 |
| 005930 | 2026-12-04 | 32 | 15 |
| 067370 | 2026-12-04 | 21 | 9 |
| CUSZ26 | 2026-11-16 ~ 2026-12-04 | 1,018 | 716 |
| MCAZ26 | 2026-12-01 ~ 2026-12-08 | 363 | 500 |

주식 14개 전략 × 4종목에서는 진입이 없었다. 해외선물 19개 전략 × 2계약에서는 **흑자 11개, 적자 23개, 청산 완료 거래가 없는 조합 4개**였다. 이 수치는 조합 수이며 개별 거래의 승률과 구별된다. 총 349건을 청산했고 종료 시 10건이 남았다.

각 칸은 **기본 순손익 / 비용 2배 순손익 / 청산 건수** 순서다. †는 마지막에 미청산 1건이 남아 그 손익을 제외한 경우다. 통화가 달라 열 간 손익을 합산하지 않았다.

| 전략 ID | CUSZ26 (CNY) | MCAZ26 (USD) |
|---|---:|---:|
| `drift-breadth` | +2002 / +1834 / 7 | -326 / -382 / 4 |
| `volatility-budget` | -674 / -1058 / 16 | -512 / -624 / 8 |
| `downside-skew` | -46 / -142 / 4 | +265 / +195 / 5 |
| `variance-fade` | -352 / -904 / 23† | +232 / +204 / 2 |
| `spring-test` | -454 / -598 / 6 | -12 / -54 / 3† |
| `double-bottom` | 신호 없음 | 신호 없음 |
| `engulfing-turn` | -14 / -278 / 11 | +89 / -37 / 9† |
| `failed-auction` | -22 / -94 / 3 | 신호 없음 |
| `gap-exhaustion` | -134 / -158 / 1 | 신호만 발생 |
| `regression-trend` | +474 / +138 / 14† | -477 / -589 / 8 |
| `path-efficiency` | +22 / -506 / 22† | -161 / -287 / 9 |
| `directional-strength` | +1054 / +718 / 14† | -16 / -72 / 4 |
| `aroon-transition` | -90 / -330 / 10 | -303 / -401 / 7† |
| `scaled-macd` | -738 / -1026 / 12 | +93 / -19 / 8† |
| `chaikin-pressure` | -1160 / -1520 / 15 | -148 / -246 / 7 |
| `obv-disagreement` | +74 / -22 / 4 | -136 / -192 / 4 |
| `volume-node` | +2220 / +1860 / 15† | -633 / -731 / 7 |
| `force-recovery` | +1318 / +286 / 43† | -993 / -1231 / 17 |
| `quiet-advance` | -874 / -1378 / 21 | -54 / -138 / 6 |

## 2. 일봉 보조 실험

같은 전략을 대시보드의 일봉 시뮬레이터에서 실행했다. 하루에 한 번 판단하므로 전략의 시간 범위가 바뀐다. 다음 거래 가능 시가와 기본 수량 산정을 사용했다. 손절가는 수량 계산에 사용하며 이 경로에서는 장중 보호 주문을 재현하지 않는다. **분봉 성과를 일봉 수익률로 대체할 수 없다.**

각 칸은 **초기 자본 대비 누적 수익률 / 청산 건수** 순서다. †는 미청산 포지션의 평가손익을 포함한다. —는 체결이 없는 경우다. 연환산하지 않았다.

### 주식

일봉 1,000개 이상인 4종목, 각 2018-09-27 ~ 2026-12-04, 2,010봉이다. 초기 자본은 조합당 1,000만 원이다. 흑자 33개, 적자 22개, 거래 없음 1개로 총 1,655건을 청산했고 4건이 남았다.

| 전략 | 000660 | 000720 | 005930 | 067370 |
|---|---:|---:|---:|---:|
| `drift-breadth` | +0.916% / 13 | -4.062% / 17 | +4.480% / 21 | +2.538% / 5 |
| `inventory-overhang` | +49.661% / 40 | +8.154% / 38 | +23.583% / 39 | +10.125% / 20 |
| `volatility-budget` | +0.020% / 24 | -7.718% / 21 | +3.088% / 34 | +7.407% / 19 |
| `spring-test` | -0.113% / 8 | -0.672% / 22† | -0.087% / 5 | +0.788% / 18 |
| `double-bottom` | — | +1.909% / 2 | -1.604% / 2 | -0.954% / 1 |
| `engulfing-turn` | -6.995% / 25 | -4.187% / 23 | +1.028% / 19 | -4.905% / 25 |
| `regression-trend` | +24.825% / 40 | +7.648% / 35 | +17.844% / 40 | +6.833% / 26 |
| `path-efficiency` | -0.693% / 8 | +2.647% / 12 | -0.177% / 26 | -3.182% / 14 |
| `directional-strength` | +19.440% / 28 | +35.080% / 28 | +25.528% / 28 | +13.077% / 27 |
| `chaikin-pressure` | -1.972% / 36 | +8.966% / 31 | +10.993% / 37 | +3.269% / 28 |
| `obv-disagreement` | -6.900% / 12 | -2.563% / 11 | +0.030% / 11† | -4.224% / 12 |
| `volume-node` | -1.533% / 34† | -0.982% / 44 | +10.637% / 37 | +18.455% / 25 |
| `force-recovery` | +20.459% / 107 | -2.520% / 113† | +12.982% / 104 | -4.549% / 74 |
| `quiet-advance` | -4.907% / 50 | +17.761% / 51 | +3.060% / 42 | +5.512% / 43 |

### 해외선물

거래량이 양수인 일봉이 40개 이상이고 계약 정보가 유효한 4개 월물을 포함했다. 초기 자본은 각 결제통화 100,000단위, 최대 1계약이며 월물 교체는 없다. 흑자 8개, 적자 18개, 손익 0인 조합 50개로 총 39건을 청산했고 3건이 남았다.

| 계약 | 기간 | 거래량 양수 일봉 |
|---|---|---:|
| CUSZ26 | 2025-12-17 ~ 2026-12-04 | 244 |
| LHCZ26 | 2026-01-08 ~ 2026-12-01 | 65 |
| LSCZ26 | 2026-01-06 ~ 2026-12-07 | 128 |
| MCAZ26 | 2026-09-01 ~ 2026-12-08 | 45 |

| 전략 | CUSZ26 | LHCZ26 | LSCZ26 | MCAZ26 |
|---|---:|---:|---:|---:|
| `drift-breadth` | — | — | — | — |
| `volatility-budget` | — | -0.024% / 1 | -0.258% / 2 | — |
| `downside-skew` | -2.058% / 2 | -0.012% / 0† | — | — |
| `variance-fade` | — | — | — | — |
| `spring-test` | -2.362% / 3 | — | — | — |
| `double-bottom` | — | — | — | — |
| `engulfing-turn` | +3.074% / 4 | — | — | — |
| `failed-auction` | — | — | +0.046% / 1 | — |
| `gap-exhaustion` | +2.196% / 1 | — | — | — |
| `regression-trend` | +0.094% / 1† | — | -0.104% / 1 | — |
| `path-efficiency` | -0.624% / 1 | — | -0.317% / 3 | — |
| `directional-strength` | — | — | -0.114% / 1 | — |
| `aroon-transition` | -0.664% / 1 | +0.066% / 1 | -0.039% / 1 | — |
| `scaled-macd` | -0.322% / 3 | +0.078% / 0† | -0.292% / 3 | — |
| `chaikin-pressure` | — | -0.019% / 1 | +0.011% / 1 | — |
| `obv-disagreement` | -1.174% / 1 | -0.074% / 1 | — | — |
| `volume-node` | — | — | — | — |
| `force-recovery` | — | -0.098% / 2 | -0.253% / 2 | — |
| `quiet-advance` | — | — | +0.036% / 1 | — |

## 재현 방법

Visual Studio 개발자 PowerShell에서 저장소 루트를 기준으로 실행한다. 로컬 DB의 저장 범위나 기본 비용이 바뀌면 결과가 달라진다.

```powershell
MSBuild.exe .\tests\Mcp\MarketRead.Tests.csproj /t:Build /p:Configuration=Debug /m
.\tests\Mcp\bin\Debug\net9.0-windows\MarketRead.Tests.exe --supervisor
.\tests\Mcp\bin\Debug\net9.0-windows\MarketRead.Tests.exe --supervisor-replay '.\bin\Debug\net9.0-windows\dumbtrader.db'
```

[모의 입력 검사](../../tests/Mcp/SupervisorEntryChecks.cs)는 시장·방향·보유·미체결·스프레드·장 마감 제약과 차트 기록, 보호 가격, 역방향 움직임에서의 청산을 확인한다. [재생 코드](../../tests/Mcp/SupervisorCatalogReplay.cs)는 봉 범위(`BARS`), 분봉 거래(`LAB`), 일봉 실험(`DAY`)을 출력한다. 실계좌 주문이나 AI 호출은 실행하지 않는다.
