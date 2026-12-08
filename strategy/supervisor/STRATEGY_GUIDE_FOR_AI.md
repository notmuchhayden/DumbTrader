# DumbTrader AI 자율 운용 전략(`strategy/supervisor/*.cs`) 개발 가이드북

이 문서는 AI(및 개발자)가 DumbTrader의 **AI 자율 운용 엔진(`MarketSupervisor`)**에서 실제 자동 주문에 사용되는 `strategy/supervisor/*.cs` 전략 스크립트와 `catalog.json` 항목을 정확하게 작성하기 위한 공식 매뉴얼입니다.

> **구분 주의**:
> - 개별 관심종목 신호/시뮬레이션용(`strategy/stock/*.cs`, `strategy/ofuture/*.cs`)은 [../STRATEGY_GUIDE.md](../STRATEGY_GUIDE.md)를 따릅니다.
> - **AI 자율 운용 자동 주문용(`strategy/supervisor/*.cs`)**은 전역 객체(`SupervisorScriptInput`), 반환 타입(`SupervisorScriptOrder?`), `decimal` 연산, 무상태(Stateless) 구조가 완전히 다르므로 반드시 이 문서를 따르세요.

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
| **② 실행·리스크 엔진 (호스트)** | `MarketSupervisor`, `PositionSizer`, `SupervisorOrderManager`, `SupervisorOrderRules` | 아래 항목을 **전략 바깥에서 자동 보장**:<br>• 계좌 비중(`MaxPositionPercent`), 동시 보유 종목 수(`MaxConcurrentPositions`), 1회 최대 손실 한도(`MaxRiskPerTradePercent`) 기반 수량 계산<br>• **실시간 하드 손절 & 트레일링 스탑** (분봉 완성 전에도 틱마다 감시해 즉시 청산)<br>• 미체결 진입 주문 자동 취소(75초), 미체결 청산 주문 호가 정정(20초, 최대 3회)<br>• 일일 손실 킬스위치, 재시작 중복 주문 차단, 거래시간·호가단위·상하한가 검증 |
| **③ 실행 트리거 (`.cs` 전략)** | `strategy/supervisor/*.cs` | 완성된 분봉(`Bars`, 최대 100개)과 현재 포지션·호가를 받아 **"지금 진입/청산할지"** 판단하고, **`stopLossPrice` · `trailingStopPercent` · `allocationHint` · `Trace(...)`**를 제공 |

> **핵심 원칙**: 전략 `.cs`는 **DB 조회·수량 계산·미체결 정정·중복 주문 방지 코드를 직접 짜지 마세요.** 대신 **정확한 타점 필터(거래량·캔들·변동성·이격도·스프레드·시간대), 합리적인 손절가(`stopLossPrice`), 신호 강도별 `allocationHint`, 그리고 차트 시각화(`Trace`)**에 집중하세요.

---

## 2. Roslyn 실행 환경 · 제약사항 · 파일 첫머리 상세 주석 규칙

### 2.1 실행 환경 (`RoslynScriptRunner` + `SupervisorCatalog`)
- **최상위 C# 스크립트** 형식 (`namespace`/`class`/`Main` 없이 작성, 모든 경로에서 `SupervisorScriptOrder` 또는 `null` 반환).
- **자동 임포트(`using`)**: `System`, `System.Linq`, `System.Collections.Generic`, `System.Threading.Tasks`, `DumbTrader.Models`.
- **무상태(Stateless)**: `DbContext`와 `Context`가 제공되지 않습니다. 오직 `SupervisorScriptInput`의 프로퍼티(`Bars` 최대 100개 등)만으로 순수하게 판정합니다.
- **정밀 숫자 타입**: 가격·지표 계산은 `decimal`을 기본으로 사용합니다 (`Math.Sqrt` 등 `double` 함수가 필요할 때만 국소 변환).
- **제한**:
  - 실행 타임아웃: **5초**
  - 파일 최대 크기: **64KB (65,536자)**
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
 * 전략 ID  : breakout (상승 돌파)
 * 대상     : 국내주식 / 해외선물 · 10분봉 · 매수 진입 & 롱 보유 관리
 * 개요     : 직전 20봉 박스 상단을 거래량과 견고한 양봉으로 돌파할 때 진입하고,
 *            직전 5봉 저가 또는 ATR 기반 손절선 이탈 시 청산하는 돌파 전략이다.
 * ----------------------------------------------------------------------------
 * [진입 조건 (EnterLong)]
 *  - CanEnterLong == true, 미보유, 미체결 없음, 스프레드 <= 0.5%, 국내주식 15:10 이전
 *  - 종가 > 직전 20봉 최고가 & 양봉 마감 & 과열 이격도 제한
 *  - 거래량 >= 직전 20봉 평균 거래량 * 1.1배 (거래량 데이터 존재 시)
 *
 * [청산 / 보호 조건]
 *  - 스크립트 청산: 종가 < 직전 5봉 최저가
 *  - 호스트 실시간 보호: stopLossPrice = Max(5봉 저가, 종가 - 2.0*ATR), trailing = 2.2%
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
| `Bars` | `SupervisorBar[]` | 최근 완성봉 배열(과거 → 최신, 최대 100개). `Bars[^1]`이 방금 마감된 최신 완성봉 |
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

스크립트가 `EnterLong` / `EnterShort`에 넘기는 파라미터는 단순 참고값이 아니라 **실제 주문 수량과 실시간 자동 손절을 직접 제어**합니다.

### 4.1 `allocationHint` + `stopLossPrice` → `PositionSizer` 수량 계산
- **예산 한도**: `allocationBudget = Min(가용현금, 총추정자산 × MaxPositionPercent(기본 20%) × Clamp(allocationHint, 0.1, 2.0))`
  - 강한 추세 돌파: `1.0m ~ 1.1m`, 눌림목/VWAP: `0.95m`, 보수적 박스권/평균회귀: `0.8m ~ 0.85m` 권장.
- **손절폭 리스크 상한 (국내주식)**: `stopLossPrice > 0`을 지정하면 호스트가 1주당 손실 위험(`|LimitPrice - stopLossPrice|`)을 계산해 **`(총자산 × MaxRiskPerTradePercent(기본 1.5%)) ÷ 1주당 손실폭`** 이하로 주문 수량을 자동 축소합니다.
  - 따라서 `stopLossPrice`는 진입가와 너무 멀지도(수량 과소), 진입가 바로 코앞이지도(즉시 손절) 않게 **지지선/저항선 또는 1.5~2.2 ATR 기반의 합리적인 가격**으로 넘겨야 합니다.

### 4.2 `stopLossPrice` + `trailingStopPercent` → `SupervisorOrderManager` 실시간 감시
- 진입 주문이 접수되면 호스트가 `stopLossPrice`와 `trailingStopPercent`를 DB(`SupervisorStore`)에 영속화합니다.
- 이후 **분봉이 완성되기 전이라도 실시간 틱마다** 아래 조건을 감시해 즉시 보호 청산 주문을 냅니다:
  - **하드 손절**: 롱 `현재가 <= stopLossPrice`, 숏 `현재가 >= stopLossPrice`
  - **트레일링 스탑**: 롱(수익 전환 후) `현재가 <= 최고가 × (1 - trailingStopPercent / 100)`, 숏 `현재가 >= 최저가 × (1 + trailingStopPercent / 100)`
- **중요**: 롱 진입 시 `stopLossPrice`는 반드시 `close`보다 작아야 하며, 숏 진입 시에는 `close`보다 커야 합니다! (반대로 넣으면 진입 직후 다음 틱에서 즉시 하드 손절이 발동합니다!)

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
  2. 시뮬레이션 중: `supervisor_<id>.cs` 선택 후 시뮬레이션 실행 시 시뮬레이션 차트에 자동 표시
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
  "id": "my-strategy-id",
  "file": "MyStrategy.cs",
  "label": "한글 전략 이름",
  "regime": "적합 국면 요약",
  "markets": ["Stock", "OFuture"],
  "intervalMinutes": 5,
  "directions": ["buy", "hold"],
  "holdingSides": ["long"],
  "entryRule": "실제 .cs 진입 조건을 수치 포함 1문장으로 정확히 요약",
  "exitRule": "실제 .cs 청산 조건 + 호스트 stopLossPrice/trailingStopPercent 요약",
  "bestFor": "MarketRegimeAnalyzer 국면(Breakout/TrendUp/Pullback/Range/TrendDown/Weakness)과 권장 수치 조건",
  "avoidWhen": "사용하면 안 되는 함정 상황(과열 추격, 좁은 박스, 하락 추세 등)"
}
```
- **필수 제약 (`SupervisorCatalog` 검증)**:
  - `id`는 고유 문자열 (소문자-하이픈 권장), `file`은 `strategy/supervisor/` 폴더 내 `.cs` 파일명
  - `intervalMinutes`: `1` ~ `60` (실전 권장: `5` 또는 `10`)
  - `markets`: `["Stock"]`, `["OFuture"]`, 또는 `["Stock", "OFuture"]`
  - `directions`: `"buy"`, `"sell"`, `"short"`, `"hold"` 조합
  - `holdingSides`: `"long"`, `"short"` 조합 (보유 포지션 관리를 지원하는 방향)
  - `entryRule`, `exitRule`, `bestFor`, `avoidWhen`: **4개 모두 필수** (`SupervisorChecks` 테스트에서 누락 시 실패!)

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
   - 스프레드 컷: `var spreadOk = SpreadPercent is null or <= 0.5m;`
   - 국내주식 장 마감 직전 진입 제한 (분봉 기준 15:10~15:35 KST 차단 — 일봉 시뮬레이션·야간 테스트 호환):
     `var isIntraday = (latest.ClosedAt - Bars[^2].ClosedAt) <= TimeSpan.FromHours(1);`
     `var kst = latest.ClosedAt.ToOffset(TimeSpan.FromHours(9)).TimeOfDay;`
     `var closingWindow = IsStock && isIntraday && kst >= new TimeSpan(15, 10, 0) && kst <= new TimeSpan(15, 35, 0);`
4. **타점 품질 필터** (전략 성격에 맞게 1~2개 적용, 과적합 금지):
   - 돌파형: 거래량 동반 + 윗꼬리 과다(가짜 돌파) 배제 + 단기 과열 이격도 제한
   - 눌림목/평균회귀형: 양봉(숏은 음봉) 반전 확인 (떨어지는 칼날 금지)
   - 추세형: 이동평균 기울기 확인 + 단기 과열 이격도 제한
5. **안전한 `stopLossPrice` 산출**:
   - 롱 진입 시 `stopLossPrice < close` 보장 (예: `Math.Min(support, close - tickMargin)` 및 최대 손절폭 안전 클램프)
   - 숏 진입 시 `stopLossPrice > close` 보장
6. **차트 시각화 `Trace(...)` 필수 호출**:
   - `HOLD`(`return null;`) 시에도 핵심 지표선(`Line`/`Step`/`Band`)을 매 봉 기록
7. **시뮬레이션 & 테스트 호환**:
   - 시뮬레이션과 테스트에서는 `BestBid`/`BestAsk`가 `0`(`SpreadPercent == null`)이고, 테스트에서는 `Market == ""`일 수 있으므로 `SpreadPercent is null or <= ...` 및 `!IsStock || ...` 형태로 안전하게 처리할 것!

---

## 8. 복사해 바로 쓰는 실전 템플릿 3종

### 8.1 템플릿 A — 국내주식/해외선물 롱 진입 전략

```csharp
/* ============================================================================
 * 전략 ID  : sample-long (샘플 롱 돌파)
 * 대상     : 국내주식 / 해외선물 · 5분봉 · 매수 진입 & 롱 보유 관리
 * 개요     : 직전 20봉 고점 돌파 + 거래량 동반 시 매수하고 5봉 저가/ATR로 손절한다.
 * ----------------------------------------------------------------------------
 * [진입 조건 (EnterLong)]  종가 > 20봉 고점 & 양봉 & 거래량 >= 1.1x & 스프레드 <= 0.5%
 * [청산 조건 (ExitLong)]   종가 < 5봉 저가 / 호스트 stopLossPrice + 트레일링 2.0%
 * [차트 시각화 (Trace)]    Step(20봉 고점, 5봉 지지), Band(돌파 상태), Condition(진입/청산)
 * ============================================================================ */

if (Bars.Length < 21 || PendingBuy > 0 || PendingSell > 0)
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

var isIntraday = (latest.ClosedAt - Bars[^2].ClosedAt) <= TimeSpan.FromHours(1);
var kst = latest.ClosedAt.ToOffset(TimeSpan.FromHours(9)).TimeOfDay;
var closingWindow = IsStock && isIntraday && kst >= new TimeSpan(15, 10, 0) && kst <= new TimeSpan(15, 35, 0);
var entryGuardOk = (SpreadPercent is null or <= 0.5m) && !closingWindow;
var volumeOk = avgVol <= 0 || latest.Volume >= avgVol * 1.1m;
var candleOk = latest.Close >= latest.Open;

if (CanEnterLong && LongQuantity == 0 && ShortQuantity == 0 &&
    entryGuardOk && close > upper && volumeOk && candleOk)
{
    var safeStop = support < close ? support : close * 0.985m;
    Trace("돌파 매수 진입", StrategyTraceKind.Condition, close, $"거래량 {relVol:F2}x · 손절 {safeStop:G8}");
    return EnterLong(stopLossPrice: safeStop, trailingStopPercent: 2.0m, allocationHint: 1.0m, tag: "sample-long-entry");
}

return null;
```

### 8.2 템플릿 B — 해외선물 숏 진입 전략

```csharp
/* ============================================================================
 * 전략 ID  : sample-short (해외선물 샘플 숏 이탈)
 * 대상     : 해외선물 전용 · 5분봉 · 매도 진입 & 숏 보유 관리
 * 개요     : 직전 20봉 저점 하향 이탈 시 숏 진입, 직전 5봉 고점 돌파 시 손절한다.
 * ----------------------------------------------------------------------------
 * [진입 조건 (EnterShort)] 종가 < 20봉 저점 & 음봉 & 스프레드 <= 0.5%
 * [청산 조건 (ExitShort)]  종가 > 5봉 고점 / 호스트 stopLossPrice + 트레일링 2.2%
 * [차트 시각화 (Trace)]    Step(20봉 저점, 5봉 저항), Band(하단 이탈), Condition(진입/청산)
 * ============================================================================ */

if (Bars.Length < 21 || PendingBuy > 0 || PendingSell > 0)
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

var spreadOk = SpreadPercent is null or <= 0.5m;
if (CanEnterShort && LongQuantity == 0 && ShortQuantity == 0 &&
    spreadOk && close < lower && latest.Close <= latest.Open)
{
    var safeStop = resistance > close ? resistance : close * 1.015m;
    Trace("하단 이탈 숏 진입", StrategyTraceKind.Condition, close, $"손절 {safeStop:G8}");
    return EnterShort(stopLossPrice: safeStop, trailingStopPercent: 2.2m, allocationHint: 1.0m, tag: "sample-short-entry");
}

return null;
```

### 8.3 템플릿 C — 보유 포지션 전용 관리 전략 (`directions: ["sell", "hold"]`)

```csharp
/* ============================================================================
 * 전략 ID  : sample-protect (보유 포지션 보호 관리)
 * 대상     : 국내주식 / 해외선물 · 5분봉 · 보유 전용 (신규 진입 없음)
 * 개요     : 기존 보유 포지션이 단기 추세선(5봉 평균) 또는 평단가를 이탈하면 즉시 청산한다.
 * ----------------------------------------------------------------------------
 * [진입 조건]            없음 (보유 전용)
 * [청산 조건]            롱: 종가 < 5봉 평균 또는 평단가 / 숏: 반대
 * [차트 시각화 (Trace)]  Line(5봉 평균), Step(보유 평단가), Condition(보호 청산)
 * ============================================================================ */

if (Bars.Length < 5 || PendingBuy > 0 || PendingSell > 0)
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
