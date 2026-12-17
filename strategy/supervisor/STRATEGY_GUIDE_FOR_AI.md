# DumbTrader AI 자율 운용 전략 작성 가이드

2026-12-17 · [실행 엔진](../../Services/MarketSupervisor/MarketSupervisor.cs)과 [스크립트 입력·주문 모델](../../Models/SupervisorScriptModels.cs) 기준

## AI가 먼저 적용할 기본값

**주식 상세 / 해외선물 상세 → 설정**은 사용자 스크립트용이다. 두 상세 화면에서는 카탈로그 전략을 선택할 수 없다. 이 문서의 자율 운용 전략에는 기존 계좌 위험 설정과 주문 검증이 적용되며 상세 화면의 비율·손절·계약 수는 전달되지 않는다.

사용자의 말에서 **대상 시장, 방향, 주기, 진입·청산 조건, 수량, 손절, 미체결 처리**를 추출한다. 명시한 숫자는 단위까지 보존하고, 생략된 부분은 아래 작성 기본안으로 보충해 코드 첫 주석과 답변에 공개한다. 계좌 설정을 자동으로 바꾸거나 매매를 시작하지 않는다. 사용자가 단순히 자기 종목의 매수·매도 신호와 수량을 원하면 [관심종목용 가이드](../STRATEGY_GUIDE.md)를 먼저 적용한다.

| 항목 | 사용자가 지정하지 않은 경우 |
|---|---|
| 실행 방식 | 일반 카탈로그 전략은 `ClosedBar`, 5분 완성봉, `allowedHorizons: ["Auto"]`로 제안한다. 일봉이나 특정 주기를 요구하면 지원 경로를 확인한다. 단타는 별도 규약을 따른다. |
| 방향·중복 | 기본 롱만 허용한다. 숏은 요청받은 해외선물에만 작성한다. 미보유, 미체결 없음, `CanEnterLong` 또는 `CanEnterShort` 확인이 필요하다. 물타기·피라미딩·동시 양방향 보유·즉시 반전을 제안하지 않는다. |
| 신규 수량 | 일반 완성봉 전략은 `EnterLong` 또는 `EnterShort`에 **`allocationHint: 0.25m`**를 명시한다. 호스트 기본 비중 20%일 때 추정 자산의 **5%를 목표**로 한다. 자산의 25%를 직접 주문하는 의미가 아니다. |
| 손절·청산 | 전략의 무효화 가격을 사용하고, 별도 근거가 없으면 지정가 기준 불리한 방향 2%를 예시로 적용한다. 양수·틱 정렬·방향을 확인한다. 기본 청산은 가능한 보유량 전량이다. 신규 진입용 호가·시간 필터보다 청산 조건을 먼저 확인한다. |
| 데이터 부족 | 미확인 시장·필수 봉 부족·비정상 가격·미확인 호가·과도한 스프레드에서는 신규 주문을 제안하지 않는다. 주문 의사가 없으면 `return null;`이다. 호가 없는 시뮬레이션의 제한은 7절을 따른다. |

**비중은 엄격한 상한이 아니다.** [PositionSizer](../../Services/MarketSupervisor/PositionSizer.cs)는 예산으로 1단위도 못 사더라도 가용 자금과 위험 검사가 허용하면 1단위를 허용한다. 예를 들어 추정 자산이 100만 원이고 기본 비중과 위 가중치를 적용하면 예산은 5만 원이다. 8만 원짜리 주식도 자금·위험 조건을 만족하면 1주가 가능하다. 계좌 전체의 주문 가능 금액, 증거금, 틱 가치, 위험 설정은 스크립트 입력에 없다. **정확히 5% 이하, 최대 1계약, 1회 손실 0.25% 이하**처럼 강제 한도가 필요하면 호스트의 별도 검증이 필요하다. 보장할 수 없는 조건을 충족한다고 설명하거나 자동 실행 가능한 완성본으로 제시하지 않는다.

### 단타 요청은 먼저 실행 경로를 확인한다

- [TradingProfile](../../Services/MarketSupervisor/TradingProfile.cs)에서 `Scalp`는 `Realtime` 전용이다. 일반 `catalog.json`의 주기를 1분으로 줄이는 것만으로 단타가 되지 않는다. [실시간 단타 검증 문서](../../docs/AiTradingStyleAndRealtimeScalpingValidation.md)를 함께 본다.
- AI의 `monitor_long`과 `monitor_short`는 감시 배정이다. `hold`는 보유 관리, `watch`는 미배정이다. 내부 방향은 `buy`·`short`로 변환하고 로컬 신호가 있어야 주문 검사를 시작한다. 단타 주문은 모의투자에서만 허용하며 실서버는 관찰 전용이다.
- [realtime/Breakout.cs](realtime/Breakout.cs)와 [RealtimeRule](../../Services/MarketSupervisor/RealtimeRule.cs)을 기준으로 `return s.Price > s.BreakoutHigh ? 1 : 0;` 같은 단일 식만 작성한다. 이 한 줄은 문법 예시다. 실제 규칙에는 청산·보유 방향과 신호 재확인 조건도 필요하다. `1`은 상향, `-1`은 하향, `0`은 대기다. 수량·가격·직접 주문·`Trace` 호출은 이 식에 넣지 않는다.
- 최대 4,096자, 식 구문 노드 160개까지다. `s`의 공개 속성, 숫자 리터럴, 비교·논리·삼항·괄호·단항 음수/부정만 허용한다. 산술 이항 연산, 메서드 호출, `using`과 지시문은 거부된다. 새 전략은 `RealtimeStrategies` 등록과 로컬 평가·검증 코드 연동이 필요하다. 파일만 추가하면 선택되지 않는다.

이하 내용은 **일반 완성봉 카탈로그**에 적용한다.

---

## 목차

1. [AI 자율 운용 3계층 아키텍처와 역할 분담](#1-ai-자율-운용-3계층-아키텍처와-역할-분담)
2. [Roslyn 실행 환경 · 제약사항 · 파일 첫머리 상세 주석 규칙](#2-roslyn-실행-환경--제약사항--파일-첫머리-상세-주석-규칙)
3. [`SupervisorScriptInput` 및 `SupervisorScriptOrder` 전체 API 명세](#3-supervisorscriptinput-및-supervisorscriptorder-전체-api-명세)
4. [호스트 리스크 엔진 연동 규칙 (수량 사이징 · 하드 손절 · 트레일링)](#4-호스트-리스크-엔진-연동-규칙-수량-사이징--하드-손절--트레일링)
5. [차트 시각화 가이드 (`Trace(...)` API)](#5-차트-시각화-가이드-trace-api)
6. [`catalog.json` 등록 스키마 및 AI 연동 체크리스트](#6-catalogjson-등록-스키마-및-ai-연동-체크리스트)
7. [AI 전략 설계 체크리스트 (실전 품질 기준)](#7-ai-전략-설계-체크리스트-실전-품질-기준)
8. [복사해 바로 쓰는 실전 템플릿 3종](#8-복사해-바로-쓰는-실전-템플릿-3종)

---

## 1. AI 자율 운용 3계층 아키텍처와 역할 분담

`strategy/supervisor/*.cs` 파일이 `stock`/`ofuture` 전략보다 간결한 이유는 **리스크 관리와 주문 집행을 호스트 엔진이 전담**하기 때문입니다.

| 계층 | 담당 모듈 | 역할 |
|---|---|---|
| **① 상위 두뇌 (LLM)** | `CodexSupervisorAnalyst` + `MarketRegimeAnalyzer` | 뉴스·공시(OpenDART/GDELT)·시세·유동성·정량 국면을 분석해 종목별 방향(`buy`/`short`/`sell`/`hold`/`watch`)과 적합한 카탈로그 전략 ID를 배정 |
| **② 실행·리스크 엔진** | `MarketSupervisor`, `PositionSizer`, `SupervisorOrderManager`, `SupervisorOrderRules` | 계좌·포지션·자금·거래시간·미체결·위험 한도를 확인하고 수량과 전송 여부를 결정한다. 보호 주문도 거절·미체결될 수 있다. |
| **③ 완성봉 스크립트** | `strategy/supervisor/*.cs` | 제공된 봉과 포지션으로 진입·청산을 제안하고 손절가·배분 가중치·차트 기록을 제공한다. |

> **핵심 원칙**: 전략 `.cs`는 **DB 조회·수량 계산·미체결 정정·중복 주문 방지 코드를 직접 짜지 마세요.** 대신 **정확한 타점 필터(거래량·캔들·변동성·이격도·스프레드·시간대), 합리적인 손절가(`stopLossPrice`), 신호 강도별 `allocationHint`, 그리고 차트 시각화(`Trace`)**에 집중하세요.

---

## 2. Roslyn 실행 환경 · 제약사항 · 파일 첫머리 상세 주석 규칙

### 2.1 실행 환경 (`RoslynScriptRunner` + `SupervisorCatalog`)
- **최상위 C# 스크립트** 형식 (`namespace`/`class`/`Main` 없이 작성, 모든 경로에서 `SupervisorScriptOrder` 또는 `null` 반환).
- **자동 임포트(`using`)**: `System`, `System.Linq`, `System.Collections.Generic`, `System.Threading.Tasks`, `DumbTrader.Models`.
- 무상태로 작성한다. `DbContext`와 `Context`가 없으며 입력의 봉 길이는 경로에 따라 다르다. 정적 변수나 외부 서비스에 상태를 저장하지 않는다.
- **정밀 숫자 타입**: 가격·지표 계산은 `decimal`을 기본으로 사용합니다 (`Math.Sqrt` 등 `double` 함수가 필요할 때만 국소 변환).
- **제한**:
  - [SupervisorCatalog](../../Services/MarketSupervisor/SupervisorCatalog.cs)의 실행 취소 예산은 5초다. 무한 루프를 중단하는 격리 환경이 아니므로 계산량과 반복 횟수를 제한한다.
  - `AssignAsync`에서 소스 길이를 1~65,536자로 검사한다. 바이트 단위와 구분한다.
  - `#r`, `#load`, `#line` 전처리 지시문 금지
  - **반환값**: 주문이 있으면 `EnterLong(...)` / `EnterShort(...)` / `ExitLong(...)` / `ExitShort(...)` 반환, 조건 미충족(대기) 시 반드시 `return null;` 반환.

### 2.2 파일 첫머리 상세 주석 규칙 (필수)

**모든 `strategy/supervisor/*.cs` 파일의 최상단(1행부터)에는 사람과 AI가 전략을 즉시 이해하고 `catalog.json`과 대조할 수 있도록 아래 형식의 상세 설명 주석 블록을 반드시 작성해야 합니다.**

필수 포함 항목:
1. **전략 ID 및 전략명** (`catalog.json`의 `id`, `label`과 일치)
2. **대상 시장 · 권장 봉 주기 · 방향** (`Stock` / `OFuture`, `5분` / `10분`, `Long` / `Short` / `보유 전용`)
3. **전략 개요** (어떤 시장 국면에서 어떤 원리로 작동하는지)
4. **진입 조건** (구체적 수치·거래량·캔들·이격도·스프레드·시간대 가드)
5. **청산 / 손절 조건** (스크립트 청산 조건 + 호스트에 전달하는 `stopLossPrice` · `trailingStopPercent`)
6. **리스크 · 비중 힌트** (`allocationHint` 및 `PositionSizer` 연동 의도)
7. **차트 시각화 항목** (`Trace(...)`로 그리는 `Line` / `Step` / `Band` / `Condition` 목록)

```csharp
/* ============================================================================
 * 전략 ID  : sample-long (20봉 고점 돌파)
 * 대상     : 국내주식 / 해외선물 · 5분봉 · 매수 진입 & 롱 보유 관리
 * 개요     : 직전 20봉 박스 상단을 거래량과 견고한 양봉으로 돌파할 때 진입하고,
 *            직전 5봉 저가 이탈 시 청산을 제안한다.
 * ----------------------------------------------------------------------------
 * [진입 조건 (EnterLong)]
 *  - CanEnterLong == true, 미보유, 미체결 없음, 스프레드 <= 0.5%, 국내주식 15:10 이전
 *  - 종가 > 직전 20봉 최고가 & 양봉 마감, 유효한 양방향 호가 필요
 *  - 거래량 >= 직전 20봉 평균 거래량 * 1.1배 (평균 > 0)
 *  - allocationHint = 0.25m, 호스트 기본 비중에서 목표 5%. 1단위 예외 있음.
 *
 * [청산 / 보호 조건]
 *  - 스크립트 청산: 종가 < 직전 5봉 최저가
 *  - 호스트 보호 요청은 Max(5봉 저가, BuyLimit × 0.98)을 틱 올림, 트레일링 2%
 *
 * [차트 시각화 (Trace)]
 *  - Step      : 20봉 돌파선, 5봉 지지선
 *  - Band      : 돌파 구간 (종가 > 20봉 고가 음영)
 *  - Condition : 돌파 진입 포착 / 지지선 손절 포착
 * ============================================================================ */
```

---

## 3. `SupervisorScriptInput` 및 `SupervisorScriptOrder` 전체 API 명세

### 3.1 전역 입력 프로퍼티 (`SupervisorScriptInput`)

| 이름 | 타입 | 설명 |
|---|---|---|
| `Bars` | `SupervisorBar[]` | 과거 → 최신 순서. 필요한 길이를 먼저 검사하고, `Bars[^1]`은 판단 봉으로 분리하여 직전 구간 계산에서 제외한다. |
| `LastPrice` | `decimal` | 최신 현재가 |
| `TickSize` | `decimal` | 최소 호가 단위 |
| `LongQuantity` | `long` | 현재 롱 보유 수량 |
| `ShortQuantity` | `long` | 현재 숏 보유 수량 (해외선물) |
| `SellableQuantity` | `long` | 매도 가능 롱 수량 (국내주식 미체결 제외 가능 수량 — **롱 청산 전 반드시 `> 0` 확인!**) |
| `PendingBuy` | `long` | 미체결 매수 잔량 (`> 0`이면 신규/청산 금지) |
| `PendingSell` | `long` | 미체결 매도 잔량 (`> 0`이면 신규/청산 금지) |
| `AveragePrice` | `decimal` | 현재 보유 포지션 평균 매입/매도 단가 (`0`일 수 있음) |
| `CanEnterLong` | `bool` | 현재 AI 운용안이 롱 신규 진입(`buy`)을 허용하는지 여부 |
| `CanEnterShort` | `bool` | 현재 AI 운용안이 숏 신규 진입(`short`)을 허용하는지 여부 (해외선물 전용) |
| `Market` | `string` | 시장 구분 (`"Stock"`, `"OFuture"`, 테스트 환경은 `""`) |
| `Symbol` | `string` | 종목코드 / 선물 계약코드 |
| `BestBid` / `BestAsk` | `decimal` | 최우선 매수1호가 / 매도1호가 (시뮬레이션/미제공 시 `0`) |
| `SpreadPercent` | `decimal?` | 호가 스프레드(%) = `(BestAsk - BestBid) / BestBid * 100` (호가 미제공 시 `null`) |
| `IsStock` / `IsOFuture` | `bool` | `Market == "Stock"` / `Market == "OFuture"` 편의 속성 |
| `BuyLimit` / `SellLimit` | `decimal` | `TickSize`에 맞춰 자동 정렬된 매수/매도 지정가 |

#### `SupervisorBar` 필드
- `ClosedAt` (`DateTimeOffset`, UTC 기준 봉 마감 시각 — 한국 시각 변환: `bar.ClosedAt.ToOffset(TimeSpan.FromHours(9))`)
- `Open`, `High`, `Low`, `Close` (`decimal`)
- `Volume` (`long`)

### 3.2 주문 반환 헬퍼 메서드

| 메서드 | 용도 | 주요 파라미터 |
|---|---|---|
| `EnterLong(...)` | 롱 신규 진입 (`AutoSize = true`, 지정가 `BuyLimit`) | `stopLossPrice`, `trailingStopPercent`, `allocationHint = 1.0m`, `tag` |
| `EnterShort(...)` | 해외선물 숏 신규 진입 (`AutoSize = true`, 지정가 `SellLimit`) | `stopLossPrice`, `trailingStopPercent`, `allocationHint = 1.0m`, `tag` |
| `ExitLong(...)` | 롱 보유 청산 (기본 전량 `SellableQuantity`, 지정가 `SellLimit`) | `quantity = null`, `tag = null` |
| `ExitShort(...)` | 해외선물 숏 보유 청산 (기본 전량 `ShortQuantity`, 지정가 `BuyLimit`) | `quantity = null`, `tag = null` |

---

## 4. 호스트 리스크 엔진 연동 규칙 (수량 사이징 · 하드 손절 · 트레일링)

### 4.1 호스트 수량 계산과 한계

[PositionSizer.SizeOrder](../../Services/MarketSupervisor/PositionSizer.cs)는 신규 진입에 다음 계산을 적용한다. 비율은 소수 단위이고 트레일링 인자는 퍼센트 단위다.

1. 기본 설정은 한 종목 20%, 동시 보유 5종목, 1회 위험 예산 1.5%, 일일 손실 한도 3%, 미체결 진입 취소 기준 75초·청산 정정 기준 20초다. 저장된 계좌 운용 설정과 해당 경로의 별도 정책이 우선한다.
2. 가용액 `F`는 주문 통화의 자금이다. 추정 자산 `E`는 국내주식에서 가용액과 보유 평균단가 기준 금액을 합산하며 최소 `F`다. 해외선물에서는 `E = F`다. 단위 소요액 `U`는 주식 지정가 또는 해외선물 개시증거금이다.
3. `B = min(F, E × MaxPositionPercent × clamp(AllocationHint ?? 1, 0.1, 2))`. 자금으로 1단위도 못 사면 보류한다. 가능하면 `min(floor(F/U), max(1, floor(B/U)))`가 예산 수량이다. `allocationHint: 0m`도 0.1로 보정되므로 주문을 원하지 않을 때는 `return null;`을 사용한다.
4. 주식의 단위 위험은 진입 지정가에서 손절가까지의 불리한 가격 차이다. 선물은 `ceil(가격 차 / 틱 크기) × 틱 가치`다. `floor(E × MaxRiskPerTradePercent / 단위 위험)`과 예산 수량 중 작은 쪽을 쓴다. 방향 오류나 한도 미달이면 거절한다. 양수 손절가가 없으면 주식은 이 위험 상한을 적용할 수 없고 선물은 수량이 0이다. 두 시장 모두 명시적 손절가를 넘긴다.
5. `EnterLong/EnterShort`의 초기 `Quantity=1`은 수량 확정값이 아니다. 수동 생성해도 `!AutoSize && Quantity > 1`일 때만 해당 값이 추가 상한이다. `Quantity=1`로 1계약만 강제할 수 없다. 시뮬레이션의 `SizeSimulationEntry`는 별도 자본·최대 수량을 사용한다.
6. `ExitLong()`은 매도 가능분, `ExitShort()`는 숏 보유분을 기본 수량으로 한다. 부분 청산을 요청하면 해당 범위 안의 양수만 사용한다. 개별 상세 시뮬레이터의 반대 신호는 전량 청산하므로 부분 체결 검증용으로 사용하지 않는다.

### 4.2 보호 주문과 실행 시점

- 롱은 `0 < stopLossPrice < BuyLimit`, 숏은 `stopLossPrice > SellLimit > 0`로 검증한다. 종가와 주문 지정가는 달라질 수 있다. `BuyLimit`은 현재가를 틱 단위로 내리고 `SellLimit`은 올린다.
- [SupervisorOrderManager](../../Services/MarketSupervisor/SupervisorOrderManager.cs)는 보유 중 하드 손절과 유리하게 움직인 뒤의 트레일링을 평가한다. 롱은 최고가에서, 숏은 최저가에서 반대로 움직인 비율을 쓴다. `trailingStopPercent: 2m`은 2%다. 보호 주문은 봉 마감 전에도 가능하지만 매 틱 즉시 체결이나 손실 한도를 보장할 수 없다.
- [SupervisorOrderRules](../../Services/MarketSupervisor/SupervisorOrderRules.cs)는 주문 가능 상태, 가격·틱·수량, 미체결, 동시 양방향 보유, 청산 가능량 등을 검사한다. 선물 신규 진입에는 5초 이내 양방향 호가와 2틱 이내 스프레드 확인도 필요하다. 계좌 재확인과 킬스위치를 우회하는 코드를 넣지 않는다.

---

## 5. 차트 시각화 가이드 (`Trace(...)` API)

`SupervisorScriptInput`은 주문 반환 여부(`null` 포함)와 무관하게 차트 오버레이를 기록할 수 있는 `Trace(...)` 메서드를 제공합니다.

```csharp
Trace("이동평균(20)", StrategyTraceKind.Line, slow, $"이격 {disparity:+0.0;-0.0;0.0}%");
Trace("20봉 돌파선", StrategyTraceKind.Step, upper);
Trace("상승 추세 구간", StrategyTraceKind.Band, isBullish ? 1m : 0m, $"ATR {atr:G4}");
Trace("돌파 진입", StrategyTraceKind.Condition, enterSignal ? close : null, "거래량 동반 상향 돌파");
```

- **표시 위치**:
  1. 실시간 AI 운용 중: 국내주식 대시보드 차트 및 해외선물 대시보드 차트에 `AI:<전략ID>` 시리즈로 자동 표시
  2. 카탈로그 시뮬레이션은 별도 리플레이 경로에서 검증한다. 상세 화면의 사용자 스크립트 선택 목록에 등록하지 않는다.
- **4가지 `StrategyTraceKind` 규칙**:
  - `Line`: 가격 단위 연속선 (이동평균, VWAP, 볼린저 상·중·하단)
  - `Step`: 가격 단위 계단식 기준선 (돌파 기준가, 지지/저항선, 손절 기준가)
  - `Band`: **`1` 또는 `0` 또는 `null`만 허용** (조건 충족 구간 배경 음영, `detail`에 RSI·거래량배수·이격률 등 비가격 수치 기재)
  - `Condition`: 이벤트 발생 시점의 **가격 좌표** (`null`이면 미표시) + `detail` 툴팁
- **⚠️ 절대 금지**: RSI, 거래량 배수, 밴드폭(%) 같은 비가격 숫자를 `Line`/`Step`/`Condition`의 `value`에 넣으면 차트 Y축이 찌그러집니다. 반드시 `Band`의 `detail` 또는 가격 좌표 `Condition`의 `detail`로만 표시하세요!

---

## 6. `catalog.json` 등록 스키마 및 AI 연동 체크리스트

새 `.cs` 파일을 `strategy/supervisor/`에 추가한 뒤 반드시 아래 3곳을 함께 점검·갱신하세요.

### 6.1 `strategy/supervisor/catalog.json` 항목 형식
```json
{
  "id": "sample-long",
  "file": "SampleLong.cs",
  "label": "20봉 고점 돌파",
  "trigger": "ClosedBar",
  "allowedHorizons": ["Auto"],
  "regime": "Breakout",
  "markets": ["Stock", "OFuture"],
  "intervalMinutes": 5,
  "directions": ["buy", "hold"],
  "holdingSides": ["long"],
  "entryRule": "직전 20봉 고점 초과 양봉, 직전 평균 거래량 1.1배 이상, 양방향 스프레드 0.5% 이내, 국내주식 09시 초과 15시 10분 전",
  "exitRule": "직전 5봉 최저가 하향 이탈 시 청산, 진입 시 지지선과 지정가 대비 2% 중 가까운 손절선 및 2% 추적 설정",
  "bestFor": "유동성이 충분하며 거래량을 동반하는 상향 돌파",
  "avoidWhen": "호가 미제공, 과열 추격, 거래량 부족"
}
```
8.1의 코드를 `SampleLong.cs`에 저장하고 위 객체를 기존 JSON 배열에 추가하는 예시다. 기존 항목을 덮어쓰지 않는다. `trigger` 기본값은 `ClosedBar`, `allowedHorizons` 생략 시 기본값은 `["Auto"]`다. `Auto`·`Day`·`Swing` 중 적합한 기간을 지정한다. `Scalp` 또는 실시간 규칙의 예약 ID를 넣으면 카탈로그 로딩이 실패한다.
- **등록 및 작성 조건**
  - `id`는 고유 문자열 (소문자-하이픈 권장), `file`은 `strategy/supervisor/` 폴더 내 `.cs` 파일명
  - `intervalMinutes`: `1` ~ `60` (실전 권장: `5` 또는 `10`)
  - `markets`: `["Stock"]`, `["OFuture"]`, 또는 `["Stock", "OFuture"]`
  - `directions`: `"buy"`, `"sell"`, `"short"`, `"hold"` 조합
  - `holdingSides`: `"long"`, `"short"` 조합 (보유 포지션 관리를 지원하는 방향)
  - `entryRule`, `exitRule`, `bestFor`, `avoidWhen`은 실제 코드와 일치하도록 모두 작성한다. AI가 설명을 보고 선택하므로 존재하지 않는 필터를 적지 않는다. `monitor_long` 등 단타 응답 값은 카탈로그의 `directions`에 넣지 않는다.

### 6.2 AI 연동 파일 (필요 시 함께 업데이트)
- `Services/MarketSupervisor/MarketRegimeAnalyzer.cs` → `RecommendStrategies(...)`: 해당 국면 추천 목록에 신규 `id` 추가
- `Services/MarketSupervisor/CodexSupervisorAnalyst.cs` → Playbook 프롬프트 2·3단계에 신규 전략 선택 가이드 반영
- `tests/Mcp/SupervisorChecks.cs` → 신규 전략의 진입/청산 신호 단위 검증 추가

---

## 7. AI 전략 설계 체크리스트 (실전 품질 기준)

1. **파일 첫머리 상세 헤더 주석 작성** (`id`, 대상, 개요, 진입/청산 조건, 리스크, `Trace` 항목)
2. **필수 선행 가드**:
   - `if (Bars.Length < 최소봉수 || PendingBuy > 0 || PendingSell > 0) return null;`
   - `if (close <= 0) return null;`
3. **실전 신규 진입 가드** (신규 진입 시에만 적용 — **청산은 절대 막지 말 것!**):
   - 호가 필수 전략은 `BestAsk > BestBid && SpreadPercent is > 0m and <= 0.5m`을 요구한다. 시세 유효성·호가 부재와 진입 거절 사유를 설명한다.
   - 국내주식 분봉 예시는 한국 시각으로 09시 초과, 15시 10분 미만 마감 봉만 신규 진입에 사용한다. 거래소 세션 확인은 호스트에 맡긴다.
4. **타점 품질 필터** (전략 성격에 맞게 1~2개 적용, 과적합 금지):
   - 돌파형: 거래량 동반 + 윗꼬리 과다(가짜 돌파) 배제 + 단기 과열 이격도 제한
   - 눌림목/평균회귀형: 양봉(숏은 음봉) 반전 확인 (떨어지는 칼날 금지)
   - 추세형: 이동평균 기울기 확인 + 단기 과열 이격도 제한
5. **안전한 `stopLossPrice` 산출**:
   - 롱·숏 모두 틱 정렬 후 4.2절을 적용한다. 너무 좁거나 방향이 뒤집히면 진입을 보류한다.
6. **차트 시각화 `Trace(...)` 필수 호출**:
   - `HOLD`(`return null;`) 시에도 핵심 지표선(`Line`/`Step`/`Band`)을 매 봉 기록
7. **시뮬레이션 & 테스트 호환**:
   - 아래 예시는 실제 양방향 호가가 없으면 신규 진입하지 않는다. 상세 시뮬레이션은 호가가 0일 수 있어 이때 진입 0건이 정상이다. 호가 필터가 필요한 전략은 유효·누락·역전·과대 스프레드 입력을 별도 테스트한다. 호가를 사용하지 않는 과거 비교 버전은 명확히 구분한다.
   - 전달 전 `.cs`와 JSON을 함께 검증하고 정상 진입, 미체결, 보유 청산, 과거 봉 부족, 1단위 예외, 손절 방향 오류, 국내주식 숏 금지를 시험한다. 미검증 경로는 명시한다.

---

## 8. 복사해 바로 쓰는 실전 템플릿 3종

### 8.1 템플릿 A — 국내주식/해외선물 롱 진입 전략

```csharp
/* ============================================================================
 * 전략 ID  : sample-long (샘플 롱 돌파)
 * 대상     : 국내주식 / 해외선물 · 5분봉 · 매수 진입 & 롱 보유 관리
 * 개요     : 직전 20봉 고점 돌파와 거래량 확인. 가중치 0.25, 손절은 5봉 지지와 2% 중 가까운 쪽.
 * ----------------------------------------------------------------------------
 * [진입 조건 (EnterLong)]  종가 > 20봉 고점 & 양봉 & 거래량 >= 1.1x & 스프레드 <= 0.5%
 * [청산 조건 (ExitLong)]   종가 < 5봉 저가 / 호스트 stopLossPrice + 트레일링 2.0%
 * [차트 시각화 (Trace)]    Step(20봉 고점, 5봉 지지), Band(돌파 상태), Condition(진입/청산)
 * ============================================================================ */

if (Bars.Length < 21 || PendingBuy > 0 || PendingSell > 0 || TickSize <= 0 || LastPrice <= 0 || (!IsStock && !IsOFuture))
    return null;

var latest = Bars[^1];
var close = latest.Close;
if (close <= 0)
    return null;

var window = Bars.Skip(Bars.Length - 21).Take(20).ToArray();
var upper = window.Max(bar => bar.High);
var support = window.TakeLast(5).Min(bar => bar.Low);
var avgVol = window.Average(bar => (decimal)bar.Volume);
var relVol = avgVol > 0 ? latest.Volume / avgVol : 1.0m;

Trace("20봉 돌파선", StrategyTraceKind.Step, upper);
Trace("5봉 지지선", StrategyTraceKind.Step, support);
Trace("상단 돌파 구간", StrategyTraceKind.Band, close > upper ? 1m : 0m, $"거래량 {relVol:F2}x");

if (LongQuantity > 0 && SellableQuantity > 0 && close < support)
{
    Trace("지지선 이탈 청산", StrategyTraceKind.Condition, close, $"종가 {close:G8} < 지지 {support:G8}");
    return ExitLong(tag: "sample-long-stop");
}

var kst = latest.ClosedAt.ToOffset(TimeSpan.FromHours(9)).TimeOfDay;
var timeOk = !IsStock || (kst > TimeSpan.FromHours(9) && kst < new TimeSpan(15, 10, 0));
var entryGuardOk = timeOk && BestAsk > BestBid && SpreadPercent is > 0m and <= 0.5m;
var volumeOk = avgVol > 0 && latest.Volume >= avgVol * 1.1m;
var candleOk = latest.Close > latest.Open;

if (CanEnterLong && LongQuantity == 0 && ShortQuantity == 0 &&
    entryGuardOk && close > upper && volumeOk && candleOk)
{
    var safeStop = decimal.Ceiling(Math.Max(support, BuyLimit * 0.98m) / TickSize) * TickSize;
    if (safeStop <= 0 || safeStop >= BuyLimit) return null;
    Trace("돌파 매수 진입", StrategyTraceKind.Condition, close, $"거래량 {relVol:F2}x · 손절 {safeStop:G8}");
    return EnterLong(stopLossPrice: safeStop, trailingStopPercent: 2.0m, allocationHint: 0.25m, tag: "sample-long-entry");
}

return null;
```

### 8.2 템플릿 B — 해외선물 숏 진입 전략

```csharp
/* ============================================================================
 * 전략 ID  : sample-short (해외선물 샘플 숏 이탈)
 * 대상     : 해외선물 전용 · 5분봉 · 매도 진입 & 숏 보유 관리
 * 개요     : 직전 20봉 저점 하향 이탈. 가중치 0.25, 손절은 5봉 저항과 2% 중 가까운 쪽.
 * ----------------------------------------------------------------------------
 * [진입 조건 (EnterShort)] 종가 < 20봉 저점 & 음봉 & 스프레드 <= 0.5%
 * [청산 조건 (ExitShort)]  종가 > 5봉 고점 / 호스트 stopLossPrice + 트레일링 2.2%
 * [차트 시각화 (Trace)]    Step(20봉 저점, 5봉 저항), Band(하단 이탈), Condition(진입/청산)
 * ============================================================================ */

if (!IsOFuture || Bars.Length < 21 || PendingBuy > 0 || PendingSell > 0 || TickSize <= 0 || LastPrice <= 0)
    return null;

var latest = Bars[^1];
var close = latest.Close;
if (close <= 0)
    return null;

var window = Bars.Skip(Bars.Length - 21).Take(20).ToArray();
var lower = window.Min(bar => bar.Low);
var resistance = window.TakeLast(5).Max(bar => bar.High);

Trace("20봉 하단 이탈선", StrategyTraceKind.Step, lower);
Trace("5봉 저항선", StrategyTraceKind.Step, resistance);
Trace("하단 이탈 구간", StrategyTraceKind.Band, close < lower ? 1m : 0m);

if (ShortQuantity > 0 && close > resistance)
{
    Trace("저항선 돌파 손절", StrategyTraceKind.Condition, close, $"종가 {close:G8} > 저항 {resistance:G8}");
    return ExitShort(tag: "sample-short-stop");
}

var spreadOk = BestAsk > BestBid && SpreadPercent is > 0m and <= 0.5m;
if (CanEnterShort && LongQuantity == 0 && ShortQuantity == 0 &&
    spreadOk && close < lower && latest.Close < latest.Open && latest.Volume > 0)
{
    var safeStop = decimal.Floor(Math.Min(resistance, SellLimit * 1.02m) / TickSize) * TickSize;
    if (SellLimit <= 0 || safeStop <= SellLimit) return null;
    Trace("하단 이탈 숏 진입", StrategyTraceKind.Condition, close, $"손절 {safeStop:G8}");
    return EnterShort(stopLossPrice: safeStop, trailingStopPercent: 2.2m, allocationHint: 0.25m, tag: "sample-short-entry");
}

return null;
```

### 8.3 템플릿 C — 보유 포지션 전용 관리 전략 (`directions: ["sell", "hold"]`)

```csharp
/* ============================================================================
 * 전략 ID  : sample-protect (보유 포지션 보호 관리)
 * 대상     : 국내주식 / 해외선물 · 5분봉 · 보유 전용 (신규 진입 없음)
 * 개요     : 보유 포지션이 단기 추세선(5봉 평균) 또는 평단가를 이탈하면 청산을 제안한다.
 * ----------------------------------------------------------------------------
 * [진입 조건]            없음 (보유 전용)
 * [청산 조건]            롱: 종가 < 5봉 평균 또는 평단가 / 숏: 반대
 * [차트 시각화 (Trace)]  Line(5봉 평균), Step(보유 평단가), Condition(보호 청산)
 * ============================================================================ */

if (Bars.Length < 5 || PendingBuy > 0 || PendingSell > 0 || TickSize <= 0 || LastPrice <= 0)
    return null;

var close = Bars[^1].Close;
if (close <= 0)
    return null;

var ma5 = Bars.TakeLast(5).Average(bar => bar.Close);
Trace("단기 방어선(MA5)", StrategyTraceKind.Line, ma5);
if (AveragePrice > 0)
    Trace("보유 평단가", StrategyTraceKind.Step, AveragePrice);

if (LongQuantity > 0 && SellableQuantity > 0 && (close < ma5 || (AveragePrice > 0 && close < AveragePrice)))
{
    Trace("롱 보호 청산", StrategyTraceKind.Condition, close, $"MA5 {ma5:G8}");
    return ExitLong(tag: "sample-protect-long");
}

if (ShortQuantity > 0 && (close > ma5 || (AveragePrice > 0 && close > AveragePrice)))
{
    Trace("숏 보호 청산", StrategyTraceKind.Condition, close, $"MA5 {ma5:G8}");
    return ExitShort(tag: "sample-protect-short");
}

return null;
```
