# AI 자율 종목 선정 · 전략 배정 · 실시간 자동매매 통합 개발 계획

작성일: 2026-12-06 · 상태: 개발 계획안  
관련 문서: [장중 AI 운용과 종목별 전략 실행 설계](AiMarketSupervisorDesign.md) · [자율 운용 AI의 증권사 TR 조회 설계](AutonomousAiBrokerTrDesign.md) · [국내주식 전략 신호 기반 실주문 개발 계획](StockLiveTradingPlan.md) · [Xing TR 요청·수신 구조 리팩토링 계획](XingTrRefactoringPlan.md)

---

## 1. 배경 및 목표

DumbTrader에는 이미 브로커 연동(`XingQueryExecutor`, `XingTrQuerySchedulerService`), 국내주식·해외선물 실시간 시세 수신 및 분봉 집계, 커스텀 WPF 차트(`DumbTrader.Charts`), 백테스트 시뮬레이터, 현물·선물 주문 서비스(`StockOrderService`, `OFutureOrderService`), 그리고 Codex 기반 장중 운용기(`MarketSupervisor`)가 개별 구현되어 있다.

그러나 실제 운영 관점에서 **"AI가 시장을 탐색해 스스로 종목을 고르고 → 각 종목의 현재 시장 국면에 최적화된 전략을 배정하며 → 적절한 자금 배분으로 진입·청산·미체결 관리까지 수행하고 → 그 과정이 모니터 차트와 계좌 요약에 실시간으로 반영되는 전체 루프"**는 여러 지점에서 끊어져 있다.

본 문서는 현행 코드의 단절 원인을 정확히 짚고, 기존에 구현된 개별 모듈들을 재작성 없이 유기적으로 결합하기 위한 아키텍처 변경안과 단계별 개발 계획을 정의한다.

---

## 2. 현행 코드의 6대 단절 구간 진단

| 구분 | 현행 코드 상태 | 발생하는 문제 |
| :--- | :--- | :--- |
| **1. 시장 유니버스 초기화 단절** | `SplashViewModel.InitializeAsync`는 `Task.Delay(2000)`만 수행한다. `XingSupervisorBroker.ReadUniverseAsync`는 로컬 DB(`Stocks`, `OFutureContracts`)만 읽는데, `Stocks`는 관심종목 화면에서 수동 조회해야 채워지고 `OFutureContracts`는 **수동 관심계약 전용 테이블**이다. | 로그인 후 곧바로 AI 운용을 켜면 종목 마스터가 비어 있거나 오래되어 시장 전체 탐색이 불가능하다. 해외선물은 관심계약에 미리 넣지 않은 종목을 탐색·주문(`SubmitAsync`)할 수 없다. |
| **2. AI 입력의 차트·국면 문맥 부재** | `CodexSupervisorAnalyst`는 `t1452`(거래량 상위) 12종목과 등락률 상위 12종목만 추린 뒤 **현재가·등락률·거래량 숫자 3개**만 기본 전달한다. `BrokerQueryCatalog`에 분봉 TR(`t8412`, `o3103`)이 없고, `run_tr` 결과도 `ToolResults`(`trace`)에 추가되지 않는다. | AI가 종목의 추세·박스권·돌파·변동성(ATR) 등 **시장 국면(Regime)**을 모른 채 전략을 고른다. 그 결과 배정된 전략의 진입 조건과 실제 차트 상태가 어긋나 계속 `주문 조건 대기`에만 머문다. |
| **3. 모니터·상세 화면과 AI 운용의 이원화** | 주식(`StrategyGlobals`), 선물(`OFutureStrategyGlobals`), AI 운용(`SupervisorScriptInput`)이 서로 다른 3개의 전략 규약을 쓴다. AI가 고른 종목이 실시간 피드(`S3_/K3_`, `OVC`)나 모니터 대시보드에 연결되지 않는다. | AI가 운용 중인 종목의 차트·신호·보유선을 `주식 모니터` / `해외선물 모니터`에서 볼 수 없고, 미구독 종목은 장중 급변 감지(`MarketSupervisor.OnTrade`)도 동작하지 않는다. 카탈로그 전략을 상세 화면에서 시뮬레이션할 수도 없다. |
| **4. 수량 `1` 하드코딩 및 실행 경직성** | `strategy/supervisor/*.cs`의 모든 진입 주문 수량이 `1`(1주 / 1계약)로 고정돼 있다. 전 전략이 `10분 완성봉` + `15초 TR 폴링`으로만 돌며, 거래량 없는 봉이 끼면 `최신 완성봉 대기`에 멈춘다. | 계좌 예수금·종목 가격·리스크 한도에 따른 **포지션 사이징(자금 배분)**이 전혀 안 된다. 또한 15초마다 계좌·분봉·호가 TR을 반복 호출해 TR 예산을 소모하면서도 정작 급락 시 즉각 손절하지 못한다. |
| **5. 미체결 정정·취소 및 체결 피드 미연결** | 지정가 주문 접수 후 미체결이 남으면 `blocked = true`(`미체결 또는 접수 대사 대기`)로 전략 교체와 추가 대응이 무기한 정지된다. `AccountService`의 `SC0~SC4` 실시간 체결 이벤트도 연결돼 있지 않다. | 장중 호가가 도망가 미체결이 발생하면 사람이 증권사 앱에서 직접 취소하기 전까지 자동매매가 멈추며, 체결 직후 우측 `계좌 요약`과 포지션 상태가 즉시 동기화되지 않는다. |
| **6. 운용안 만료 공백 및 관제 가시성 부족** | `SupervisorPlan` 유효기간이 분석 시작 후 15분으로 짧아 분석 지연·재시도 시 쉽게 만료(`신규 진입 보류`)된다. 계좌 설정도 저장되지 않으며 단계별 탈락·대기 사유가 화면에 표시되지 않는다. | 사용자가 앱을 켤 때마다 수동 설정을 반복해야 하고, 현재 왜 종목이 안 골라졌는지·왜 주문이 안 나가는지 화면에서 원인을 파악하기 어렵다. |

---

## 3. 목표 통합 아키텍처

개별 기능을 하나의 **5단계 순환 파이프라인**으로 연결하고, 실시간 시세 스토어·주문 원장·모니터 UI가 동일한 상태를 공유하도록 통합한다.

```mermaid
flowchart TD
    Boot["1. 로그인 · 스플래시 마스터 동기화\n(t8430 전종목 · o3101 전계약 마스터)"] --> Scan["2. 다중 조건 시장 스캐너\n(거래대금 · 등락률 · 거래량 급증 · 보유/관심)"]
    Scan --> Regime["3. 국면(Regime) 및 기술 지표 요약기\n(추세 · 돌파 · 박스권 · ATR · 호가 스프레드)"]
    Regime --> AI["4. CodexSupervisorAnalyst\n(시황/뉴스/공시/수급 TR 결합 → 종목 선정 & 최적 전략·비중 배정)"]
    AI --> Hub["5. 통합 실행 허브 (MarketSupervisor)\n- 실시간 피드(S3_/K3_/OVC) 자동 구독\n- 완성봉 이벤트 평가 + 실시간 손절 감시\n- PositionSizer 기반 주문 수량 산출\n- 미체결 타임아웃 자동 정정·취소"]
    Hub --> Order["StockOrderService / OFutureOrderService\n+ 실시간 체결 이벤트(SC0~SC4 · 선물 대사)"]
    Order --> Hub
    Hub --> UI["통합 화면 동기화\n- 주식/해외선물 모니터 카드 및 차트 마커\n- AI 운용 파이프라인 관제\n- 우측 계좌 요약 실시간 갱신"]
```

### 핵심 설계 변경 원칙

1. **AI는 '종목 선정 + 국면별 전략 선택 + 리스크 등급(비중)'에 집중하고, 가격·수량·체결 관리는 결정론적 엔진이 수행한다.**
2. **모니터 대시보드와 실시간 분봉 스토어를 AI 운용과 공유한다.** AI가 선택한 종목은 자동으로 실시간 구독 및 모니터 노출 대상이 되어 TR 중복 호출을 줄이고 차트 가시성을 확보한다.
3. **단일 표준 전략 계약(`SupervisorScriptInput` 확장)으로 실시간 실행과 상세 화면 시뮬레이션을 통합한다.** 카탈로그 전략을 상세 화면에서 그대로 백테스트·검증할 수 있게 한다.

---

## 4. 영역별 상세 변경 제안

### 4.1 마스터 자동 부트스트랩 및 다중 시장 스캐너 (`Phase 1`)

* **스플래시 초기화 실제화 (`SplashViewModel` · `MarketMasterService` 신설)**:
  * 로그인 성공 직후 스플래시 단계에서 국내주식 종목 마스터(`t8430`)와 해외선물 전체 계약 마스터(`o3101`)를 조회해 최신 상태로 동기화한다(당일 이미 갱신된 경우 캐시 사용).
  * `DumbTraderDbContext`에서 해외선물 **전체 계약 마스터(`OFutureMasterContracts` 또는 `OFutureContract.IsWatchlist` 구분)**와 **사용자 관심계약**을 분리한다. 이를 통해 `XingSupervisorBroker.ReadUniverseAsync`와 `SubmitAsync`가 수동 관심계약 밖의 근월물 활성 계약도 정상 탐색·주문할 수 있게 한다.
* **국내주식·해외선물 후보 스캐너 고도화 (`XingSupervisorBroker.Market.cs`)**:
  * 단순 거래량 상위(`t1452`) 단일 기준에서 벗어나 **거래대금 상위(`t1463`) · 등락률 상위(`t1441`) · 거래량 급증 · 사용자 관심종목 · 현재 보유/미체결 종목**을 결합한다.
  * 1차 정량 필터(최소 거래대금 기준, 관리·투자경고·정리매매 제외, ETF/우선주 구분, 해외선물 잔존 만기일 및 거래 가능 세션 확인, 과도한 호가 스프레드 제외)를 거친 **실거래 가능 후보군(Tradable Candidates)**만 2단계로 넘긴다.

### 4.2 시장 국면(Regime) 특징량 산출 및 AI 전략 매칭 고도화 (`Phase 2`)

* **사전 국면 분석기 (`MarketRegimeAnalyzer` 신설)**:
  * AI 호출 전 후보 종목(상위 15~25개 및 보유 종목)의 일봉·분봉 요약치를 계산해 프롬프트 입력(`CandidateRegimeSummary`)에 포함한다:
    * 추세 지표: `MA5`, `MA20`, `MA60` 배열 상태, 20봉 회귀 기울기, 전일 대비 위치
    * 돌파/박스권 지표: 20봉 최고가·최저가 대비 현재가 위치(`%`), 최근 박스권 폭(`Width %`), 직전 평균 대비 거래량 배수(`RVOL`)
    * 변동성 및 호가: `ATR(14)` 비율, 최우선 매수·매도 호가 스프레드(틱 수)
    * **추천 국면 힌트**: 정량 규칙으로 계산한 1차 국면(`TrendUp`, `Breakout`, `Range`, `Pullback`, `Weakness`, `TrendDown`)을 함께 제공해 AI가 뉴스·공시·수급과 대조하여 최종 전략을 선택하게 한다.
* **AI 도구 루프 결함 수정 및 분봉 TR 카탈로그 확장 (`CodexSupervisorAnalyst` · `BrokerQueryCatalog`)**:
  * `CodexSupervisorAnalyst`에서 `run_tr` 실행 시 요약 결과를 `trace`(`ToolResults`)에도 즉시 추가하여 다음 라운드에서 모델이 방금 조회한 TR 응답을 정확히 인지하도록 수정한다.
  * `BrokerQueryCatalog`에 국내주식 분봉(`t8412`, `stock.minute_bars`)과 해외선물 분봉(`o3103`, `future.minute_bars`) 읽기 정의를 추가한다.
* **운용안 유효기간 및 연속성 개선 (`MarketSupervisor`)**:
  * 기본 유효기간을 15분에서 **30분(시장별 설정 가능)**으로 늘리고, 새 분석이 진행 중인 동안에는 직전 유효 운용안에 **유예 구간(Grace Period, 예: 5분)**을 두어 분석 시간 동안 진입/관리가 끊기지 않도록 개선한다.

### 4.3 전략 카탈로그 확장, 포지션 사이징 및 통합 백테스트 연결 (`Phase 3`)

* **전략 카탈로그 다변화 (`strategy/supervisor/catalog.json`)**:
  * 단일 10분봉 고정에서 벗어나 시장 상황과 시간대에 맞는 전략 라인업을 구성한다:
    * `opening-breakout` (장 초반 변동성/시초가 범위 돌파 · 1분/5분봉)
    * `trend-long` (상승 추세 추종 · 5분/10분봉)
    * `pullback-long` (상승 추세 중 단기 눌림목 반등 진입 · 5분봉)
    * `range-scalp` (횡보 박스권 하단 매수·상단 청산 · 5분/10분봉)
    * `defensive-exit` (약세 전환 보유분 분할 축소·청산 및 트레일링 방어)
    * `trend-short` / `breakout-short` (해외선물 하락 추세·하단 이탈 매도 진입)
* **동적 자금 배분 및 포지션 사이징 (`PositionSizer` 신설)**:
  * 스크립트에서 `Quantity = 1`을 하드코딩하지 않고 **신호 종류(`EntryLong`, `EntryShort`, `ExitAll`, `ExitPartial`)와 기준 손절가(`StopPrice`), 비중 힌트**를 반환하도록 `SupervisorScriptOrder`를 확장한다.
  * `PositionSizer`가 계좌 가용 현금/증거금, **최대 동시 보유 종목 수(예: 주식 5종목, 선물 2계약)**, **종목당 최대 투입 비중(예: 가용 자산의 15%)**, **1회 거래당 최대 허용 손실폭(예: 계좌 자산의 1%)**을 기준으로 실제 주문 수량을 자동 계산한다(최소 1주 미만이면 `예산 부족`으로 진입 보류).
* **시뮬레이터 호환 어댑터 (`SimulationService` · `OFutureSimulationService`)**:
  * `주식 상세`와 `해외선물 상세`의 주전략 선택 목록에서 `strategy/supervisor/*.cs` 카탈로그 전략도 선택해 과거 봉 데이터로 시뮬레이션과 거래별 원장 검증을 수행할 수 있도록 실행 어댑터를 연결한다.

### 4.4 이벤트 기반 실시간 실행, 손절 감시 및 미체결 수명주기 관리 (`Phase 4`)

* **실시간 피드 자동 구독 및 로컬 완성봉 연동 (`MarketFeedCoordinator` 신설)**:
  * `MarketSupervisor`에서 활성화된 종목(보유 포지션 + AI 선정 종목)을 `StockRealDataService`(`S3_`/`K3_`) 및 `OFutureRealDataService`(`OVC`)에 자동 구독 등록하고, 운용 대상에서 제외되면 구독을 해제한다(기존 사용자 관심종목 구독과 참조 카운트 방식으로 공존).
  * 15초마다 전 종목의 60분봉 TR을 다시 요청하는 대신, 최초 배정 시에만 과거 분봉을 백필하고 이후에는 `StockMinuteBarStore` / `OFutureLiveBarStore`의 **실시간 완성봉 이벤트**로 전략을 즉시 평가한다. 거래량이 없는 구간은 직전 종가 기반 합성 보합봉(0거래량 봉) 규칙을 명시해 `최신 완성봉 대기` 교착을 해소한다.
* **2단 실행 구조 (완성봉 진입 + 실시간 틱 리스크 방어)**:
  * 신규 진입과 일반 추세 청산은 완성봉 마감 시점에 평가한다.
  * 보유 포지션에 대한 **하드 손절가(Hard Stop) 및 최고가 대비 트레일링 스탑**은 실시간 체결 틱 수신 시 즉시 평가해 급변장에서 다음 5~10분봉 마감까지 기다리지 않고 청산 주문을 내보낸다.
* **미체결 주문 자동 정정·취소 (`SupervisorOrderManager`)**:
  * 지정가 진입 주문이 설정 시간(예: 60~90초) 동안 미체결로 남고 현재가가 멀어지면 자동으로 취소(`CSPAT00800` / `CIDBT01000`)하여 예산을 회수한다.
  * 청산/손절 주문이 일정 시간(예: 15~30초) 미체결이면 최우선 상대호가 또는 시장가로 정정(`CSPAT00700` / `CIDBT00900`)해 포지션 청산 지연을 방지한다.
* **실시간 체결 이벤트 및 계좌 요약 통합 (`AccountService` 연동)**:
  * 국내주식 `SC0~SC4` 실시간 주문·체결 이벤트(`StockLiveOrderLedger`)를 `MarketSupervisor`와 연결해 주문 상태(`pending` → `accepted` → `partially_filled` → `filled` / `cancelled`)를 즉시 갱신하고, 체결 시 `AccountService`를 통해 우측 `계좌 요약` 잔고를 자동 새로고침한다.

### 4.5 모니터·상세·AI 운용 화면 통합 연결 (`Phase 5`)

* **주식 모니터 / 해외선물 모니터 연동 (`StockDashboardViewModel` · `OFutureDashboardViewModel`)**:
  * 대시보드 카드 목록에 `관심종목`뿐 아니라 현재 **`AI 운용 활성 종목`**이 함께 표시되도록 연결한다(카드에 `[AI · 상승 돌파]` 등 배지 및 보유/대기 상태 표시).
  * 종목 카드를 선택하면 해당 종목에 배정된 AI 전략의 진입 기준선·손절선·실주문 체결 마커가 커스텀 차트(`StockChart`) 위에 그대로 오버레이된다.
* **AI 운용 관제 화면 강화 및 설정 영속화 (`MarketSupervisorView`)**:
  * 선택한 운용 계좌, 종목당 최대 투자 비중, 최대 동시 보유 종목 수, 일일 손실 한도(킬 스위치)를 `SupervisorStore`에 저장해 재실행 시 계좌 선택을 복원한다(단, 실주문 자동 매매 스위치는 안전을 위해 명시적 시작 또는 확인 유지).
  * 관제 화면 상단에 **파이프라인 요약 바**(`스캔 후보 N건 → 국면 통과 M건 → AI 선정 K건 → 보유 P건 / 미체결 O건 · 다음 분석까지 남은 시간`)를 배치하고, 종목 행 더블클릭 시 해당 종목의 모니터/상세 차트로 즉시 이동하도록 연결한다.

---

## 5. 단계별 개발 일정 및 완료 기준

| 단계 | 핵심 작업 | 수정·신설 대상 파일 | 완료 검증 기준 |
| :--- | :--- | :--- | :--- |
| **Phase 1**<br>유니버스 & 스캐너 연결 | - 스플래시 전종목(`t8430`)·전계약(`o3101`) 마스터 자동 동기화<br>- 선물 마스터 DB와 수동 관심계약 분리<br>- 거래대금·등락률·급증 다중 스캐너 및 1차 유동성 필터 | `ViewModels/SplashViewModel.cs`<br>`Services/DumbTraderDbContext.cs`<br>`Services/OFutureDataService.cs`<br>`Services/MarketSupervisor/XingSupervisorBroker.Market.cs` | 앱 최초 실행 및 로그인 직후 별도 화면 조작 없이 국내주식 전체·해외선물 근월물 전체에서 거래 가능 후보가 추출되고, 미등록 선물 계약도 주문 검증을 통과한다. |
| **Phase 2**<br>국면 분석 & AI 판단 고도화 | - `MarketRegimeAnalyzer` 정량 국면 지표 산출<br>- `BrokerQueryCatalog` 분봉 TR 추가 및 `run_tr` `trace` 버그 수정<br>- 운용안 유효기간/유예 구간 적용 | `Services/MarketSupervisor/MarketRegimeAnalyzer.cs` (신설)<br>`Services/MarketSupervisor/CodexSupervisorAnalyst.cs`<br>`Services/Research/BrokerQueryCatalog.cs`<br>`Services/MarketSupervisor/MarketSupervisor.cs` | AI 프롬프트에 추세·돌파·박스권·ATR 요약이 전달되고, AI가 차트 국면과 일치하는 전략을 선택하며 `run_tr` 결과가 후속 라운드에 정상 반영된다. |
| **Phase 3**<br>포지션 사이징 & 전략 확장 | - `PositionSizer` 및 계좌 리스크 한도(종목당 비중·최대 보유 종목·일일 손실 제한) 도입<br>- 다주기 카탈로그 전략 확장<br>- 상세 시뮬레이터 카탈로그 어댑터 연결 | `Services/MarketSupervisor/PositionSizer.cs` (신설)<br>`Models/SupervisorScriptModels.cs`<br>`Services/MarketSupervisor/SupervisorOrderRules.cs`<br>`strategy/supervisor/*`<br>`Services/SimulationService.cs`, `OFutureSimulationService.cs` | 계좌 예수금과 주가에 맞는 주문 수량이 계산되고(단순 1주 고정 해소), 상세 화면에서 카탈로그 전략을 선택해 시뮬레이션 결과를 확인할 수 있다. |
| **Phase 4**<br>이벤트 실행 & 미체결·체결 통합 | - AI 선정 종목 실시간 피드 자동 구독/해제<br>- 로컬 완성봉 이벤트 기반 평가 + 실시간 틱 손절<br>- 미체결 타임아웃 자동 취소·정정<br>- `SC0~SC4` 및 계좌 요약 연동 | `Services/MarketSupervisor/MarketFeedCoordinator.cs` (신설)<br>`Services/MarketSupervisor/SupervisorOrderManager.cs` (신설)<br>`Services/MarketSupervisor/MarketSupervisor.cs`<br>`Services/AccountService.cs` | 불필요한 15초 분봉 폴링 없이 완성봉 마감 즉시 진입 평가가 수행되고, 미체결 장기 방치 시 자동 취소·정정되며 체결 즉시 우측 계좌 요약이 갱신된다. |
| **Phase 5**<br>모니터 차트 & 관제 UI 연결 | - 주식·선물 모니터에 AI 운용 활성 종목 카드 및 차트 가이드라인/마커 통합<br>- AI 운용 파이프라인 단계별 상태 표시 및 리스크 설정 저장<br>- 종목 더블클릭 차트 이동 | `ViewModels/StockDashboardViewModel.cs`<br>`ViewModels/OFutureDashboardViewModel.cs`<br>`Views/MarketSupervisorView.xaml(.cs)`<br>`Views/SupervisorStatusPanel.xaml(.cs)` | AI가 새로 고른 종목이 모니터 대시보드에 즉시 나타나 차트로 매매 지점을 볼 수 있고, 관제 화면에서 단계별 후보 수·대기 사유·손실 한도 상태를 확인할 수 있다. |

---

## 6. 리스크 및 안전장치

1. **과도한 TR 호출 방지**: 스캐너와 초기 분봉 백필은 모두 공용 `XingTrQuerySchedulerService`의 우선순위(`Order > Interactive > Background > Ai`) 안에서 동작하며, 한 번 백필된 종목은 실시간 체결 집계(`StockMinuteBarStore`, `OFutureLiveBarStore`)로 이어받아 반복 TR 조회를 최소화한다.
2. **일일 손실 한도 및 킬 스위치(Kill Switch)**: 계좌별 당일 실현+미실현 손실이 설정 한도(예: -3%)에 도달하거나 연속 주문 거부/오류가 발생하면 신규 진입을 즉시 자동 차단(`AutoEntryPaused`)하고 기존 보유분 방어 청산만 허용한다.
3. **세션 전환 및 재시작 복구**: 앱 재시작 시 기존 보유분과 `SupervisorAssignments`를 먼저 대사(`Reconcile`)하여, 직전에 AI가 매수해 둔 종목이 관리 전략 없이 방치되지 않도록 기존 배정 전략을 자동 복원한다.
