# DumbTrader 전략 스크립트(.cs) AI 개발 가이드북

이 문서는 AI(및 개발자)가 DumbTrader의 `strategy/` 폴더에 들어가는 **C# Roslyn 전략 스크립트(`.cs`)**를 정확하게 작성할 수 있도록, 실제 소스코드를 기준으로 **실행 환경 · 전역 객체(Globals) · 차트 시각화(추세선/보조선/기호/음영) · SQLite DB 스키마 및 조회 · 메모리 데이터 접근 · 실전 템플릿**을 정리한 공식 매뉴얼입니다.

> **AI 작성자 필수 원칙**: 사용자가 대략적인 매매 아이디어만 전달하더라도, 이 문서의 [2.4 전략 파일 첫머리 상세 주석 규칙](#24-전략-파일-첫머리-상세-주석-규칙-필수)과 [7. AI 자동 전략 작성 체크리스트](#7-ai-자동-전략-작성-체크리스트)에 따라 **파일 최상단 상세 설명 주석 · 필요한 과거 DB 조회 · 상태 캐싱 · 미래 참조 차단 · 핵심 추세선/보조선/기호/배경음영(`Traces` 및 `PriceLevels`) · 리스크/예외 방어 코드**를 자동으로 포함해 완성도 높은 `.cs` 스크립트를 생성해야 합니다.

---

## 목차

1. [전략 폴더 구조와 3가지 전략 유형](#1-전략-폴더-구조와-3가지-전략-유형)
2. [Roslyn 스크립트 실행 환경 및 필수 제약사항](#2-roslyn-스크립트-실행-환경-및-필수-제약사항)
3. [전략 유형별 Globals · 반환값 API 명세](#3-전략-유형별-globals--반환값-api-명세)
   - [3.1 국내주식 개별 전략 (`strategy/stock/*.cs`)](#31-국내주식-개별-전략-strategystockcs)
   - [3.2 해외선물 개별 전략 (`strategy/ofuture/*.cs`)](#32-해외선물-개별-전략-strategyofuturecs)
   - [3.3 AI 자율 운용 카탈로그 전략 (`strategy/supervisor/*.cs`)](#33-ai-자율-운용-카탈로그-전략-strategysupervisorcs)
4. [차트 시각화 가이드 (신호 · 추세선 · 보조선 · 기호 · 배경 음영)](#4-차트-시각화-가이드-신호--추세선--보조선--기호--배경-음영)
5. [DB(`DumbTraderDbContext`) 전체 스키마 및 조회 가이드](#5-dbdumbtraderdbcontext-전체-스키마-및-조회-가이드)
6. [DumbTrader 메모리 데이터 접근 가이드](#6-dumbtrader-메모리-데이터-접근-가이드)
7. [AI 자동 전략 작성 체크리스트](#7-ai-자동-전략-작성-체크리스트)
8. [복사해 바로 쓰는 실전 템플릿](#8-복사해-바로-쓰는-실전-템플릿)

---

## 1. 전략 폴더 구조와 3가지 전략 유형

DumbTrader는 목적에 따라 `strategy/` 아래 3개의 하위 폴더를 사용합니다. 전략을 작성하기 전에 먼저 어떤 폴더에 들어갈 전략인지 확인하세요.

| 폴더 | 대상 | 실행 시점 | Globals 타입 | 반환 타입 | 주문 여부 |
|---|---|---|---|---|---|
| `strategy/stock/*.cs` | 국내주식 개별 관심종목 | 실시간 체결 틱(`S3_`/`K3_`)마다 1회 + 일봉 시뮬레이션 | `StrategyGlobals` | `ScriptResult` | **신호 전용** (차트 마커/트레이스 + 로그 + 시뮬레이션) |
| `strategy/ofuture/*.cs` | 해외선물 개별 관심계약 | 실시간 체결 틱(`OVC`)마다 1회(또는 완성봉 페이퍼) + 일봉/분봉 시뮬레이션 | `OFutureStrategyGlobals` | `ScriptResult` | **신호/페이퍼 전용** (주문 미전송) |
| `strategy/supervisor/*.cs` | AI 자율 운용 카탈로그 | `MarketSupervisor`가 분봉 완료 시 실행 + 시뮬레이션 호환 | `SupervisorScriptInput` | `SupervisorScriptOrder?` | **실제 자동 주문 실행** (`catalog.json` 등록 필요) |

### 파일 배치 및 이름 규칙
- **UI 자동 인식**: `strategy/stock/` 또는 `strategy/ofuture/` 폴더에 `*.cs` 파일을 넣으면 각 상세 화면의 전략 선택 드롭다운에 자동 표시됩니다.
  - 실행 중인 앱은 빌드 출력 폴더(`AppContext.BaseDirectory\strategy\...`)를 읽습니다. 프로젝트 소스(`DumbTrader\strategy\...`)에 파일을 추가하면 빌드 시 자동 복사(`PreserveNewest`)되며, 앱 재빌드 없이 바로 테스트하려면 실행 폴더의 `strategy\`에도 동일 파일을 배치하세요.
- **예약 접두사 금지**: `supervisor_<id>.cs` 이름은 AI 카탈로그 시뮬레이션용 예약 형식이므로 일반 전략 파일명으로 사용하지 마세요.
- **해외선물 완성봉 전용 파일명 규칙 (선택)**:
  - `daily_<SYMBOL>.cs`: 일봉 완성 시점에 실행되는 페이퍼 전략 (`CompletedBarIntervalMinutes == 0`)
  - `minute10_<SYMBOL>.cs`: 10분봉 완성 시점에 실행되는 페이퍼 전략 (`CompletedBarIntervalMinutes == 10`)
  - 일반 이름(예: `my_strategy.cs`)은 실시간 OVC 틱마다 실행되며, 시뮬레이션에서는 사용자가 선택한 주기(일봉/1분/5분/10분)로 실행됩니다.

---

## 2. Roslyn 스크립트 실행 환경 및 필수 제약사항

모든 전략 스크립트는 `Services/RoslynScriptRunner.cs`의 `CSharpScript.Create<object>(code, _options, globalsType)`로 컴파일·캐시되어 실행됩니다.

### 2.1 기본 문법 구조
- **C# 최상위 스크립트(Top-level Script)** 형식입니다. `namespace`, `class Program`, `Main()`을 쓰지 말고 바로 실행 문장을 작성합니다.
- 모든 실행 경로(최상위 흐름)는 반드시 `return ...;` 문으로 결과를 반환해야 합니다.
- 필요하면 스크립트 하단에 로컬 함수(`double CalcRsi(...) { ... }`)나 로컬 `class`/`record`를 선언할 수 있습니다.

### 2.2 자동 참조 어셈블리 및 기본 `using`
`RoslynScriptRunner`가 기본으로 제공하는 환경은 다음과 같습니다.

- **참조 어셈블리**:
  - `System.Private.CoreLib` (`typeof(object).Assembly`)
  - `System.Linq` (`typeof(System.Linq.Enumerable).Assembly`)
  - `System.Threading.Tasks` (`typeof(Task).Assembly`)
  - `DumbTrader` (`typeof(ScriptResult).Assembly` — `DumbTrader.Models`, `DumbTrader.Services`, `DumbTrader.ViewModels` 등의 모든 `public` 타입 접근 가능)
- **기본 자동 `using` 네임스페이스**:
  ```csharp
  using System;
  using System.Linq;
  using System.Collections.Generic;
  using System.Threading.Tasks;
  using DumbTrader.Models;
  ```
- **자동 임포트되지 않는 네임스페이스**: `DumbTrader.Services`, `System.Globalization`, `System.Text` 등은 기본 `using`에 없으므로 사용 시 파일 최상단에 `using DumbTrader.Services;`처럼 명시하거나 전체 타입명을 쓰세요.

### 2.3 절대 피해야 할 금지·주의 사항 (컴파일/런타임 오류 방지)
1. **EF Core 확장 메서드 호출 금지**: `Microsoft.EntityFrameworkCore` 어셈블리가 스크립트 참조에 명시적으로 추가되어 있지 않습니다.
   - ❌ 금지: `DbContext.StockChartDatas.AsNoTracking()`, `.ToListAsync()`, `.FirstOrDefaultAsync()`
   - ✅ 허용: `System.Linq`의 동기 LINQ 메서드만 사용 (`.Where()`, `.OrderBy()`, `.OrderByDescending()`, `.Take()`, `.Select()`, `.ToList()`, `.FirstOrDefault()`, `.Any()`, `.Count()`)
2. **전처리 지시문 금지**: `#r`, `#load`, `#line` 지시문은 보안/진단 규칙에 의해 거부됩니다.
3. **실행 시간 제한(Timeout)**:
   - 실시간 틱 실행 (`stock`, `ofuture` live, `supervisor`): **5초**
   - 해외선물 시뮬레이션/완성봉 실행: **20초**
   - 종목당 실시간 대기열은 최대 256틱이며 동시 워커는 2슬롯(`StockStrategyWorkQueue`)이므로, **매 틱마다 DB를 반복 조회하면 지연됩니다. 최초 1회만 DB에서 과거 봉을 읽어 `Context`에 저장하고 이후 틱은 메모리에서만 증분 갱신하세요.**
4. **DB 쓰기 금지**: `DbContext`는 읽기 전용으로만 사용하세요(`Add`, `Remove`, `SaveChanges` 호출 금지).
5. **로깅 과다 출력 금지**: `Logging.Log(...)`는 UI 로그창(최근 500건)에 표시되므로 **매 틱마다 호출하지 말고 `BUY`/`SELL` 신호 발생 또는 중요 상태 전환 시에만 호출**하세요.
6. **해시 기반 컴파일 캐시**: 스크립트 본문의 `SHA256` 해시로 컴파일 델리게이트가 캐시됩니다. 파일을 수정하면 다음 실행 시 자동 재컴파일됩니다.
7. **Null-Safe 호출 권장**: 단위 테스트나 경량 검증 환경에서는 `DbContext`나 `Logging`이 `null`일 수 있으므로 `Logging?.Log(...)`, `DbContext is not null` 형태로 안전하게 방어하세요.

### 2.4 전략 파일 첫머리 상세 주석 규칙 (필수)

**모든 전략 `.cs` 파일의 최상단(1행부터)에는 사람과 후속 AI가 코드를 읽지 않고도 전략의 전체 의도와 동작을 즉시 파악할 수 있도록 자세한 설명 주석 블록을 반드시 작성해야 합니다.**

필수 포함 항목:
1. **전략명 및 한 줄 요약** (어떤 철학/유형의 전략인지)
2. **대상 시장 및 실행 모드** (`국내주식` / `해외선물` / `AI 카탈로그`, 실시간·시뮬레이션 동작 방식)
3. **진입 조건** (구체적인 지표·기간·수치·필터 기준)
4. **청산 / 손절 / 익절 조건** (손절선, 트레일링 스탑, 목표가, 이탈 조건, 중복 신호 방지 규칙)
5. **사용 데이터** (조회하는 DB 테이블·봉 수, 활용하는 실시간 필드 또는 메모리 서비스)
6. **차트 시각화 항목** (차트에 그려지는 `Line`, `Step`, `Band`, `Condition`, `PriceLevels` 목록)
7. **주요 파라미터** (조정 가능한 핵심 상수와 의미)

표준 헤더 주석 형식 예시:
```csharp
/* ============================================================================
 * 전략명   : 20일 이동평균 돌파/이탈 추세추종 전략
 * 대상     : 국내주식 (strategy/stock) · 실시간 틱 & 일봉 시뮬레이션 겸용
 * 개요     : 20일 이동평균선을 핵심 기준선으로 삼아 상승 추세에서의 상향 돌파 시
 *            매수하고, 20일선 하향 이탈 또는 ATR 추적 손절 시 청산하는 전략.
 * ----------------------------------------------------------------------------
 * [진입 조건 (BUY)]
 *  - 미보유 상태 & 당일 중복 신호 없음
 *  - 현재가가 20일 이동평균선(MA20)을 상향 돌파 (직전 종가 <= 직전 MA20, 현재가 > 현재 MA20)
 *  - 추세 필터 충족: 20일선 기울기 유지(MA20 >= 직전 MA20) 및 5일선 모멘텀 확인
 *  - (실시간 전용) 체결강도(cpower) 데이터 존재 시 90 이상
 *
 * [청산 조건 (SELL)]
 *  - 보유 상태 & 당일 중복 신호 없음
 *  - 현재가가 20일선 하향 이탈 또는 14일 ATR 기반 2.2배 추적 손절가 이탈
 *
 * [사용 데이터]
 *  - DB: StockChartDatas (최초 1회 과거 최대 80거래일 일봉 로드, 미래 참조 차단)
 *  - 실시간: RealData (price, open, high, low, volume, cpower)
 *
 * [차트 시각화]
 *  - Line      : 이동평균(5), 이동평균(20), 이동평균(60)
 *  - Step      : 돌파 기준가(MA20) 또는 ATR 추적 손절가(보유 시)
 *  - Band      : 20일선 상방 추세 구간 (상승 필터 충족 구간 음영)
 *  - Condition : 상향 돌파 / 하향 이탈 발생 시점 기호 + 상세 툴팁
 *  - Guide     : StockPriceLevels (MA20 기준선, 보유 시 ATR 추적 손절가)
 * ============================================================================ */
```

---

## 3. 전략 유형별 Globals · 반환값 API 명세

### 3.1 국내주식 개별 전략 (`strategy/stock/*.cs`)

#### 주입되는 전역 프로퍼티 (`StrategyGlobals`)

| 이름 | 타입 | 설명 | 실시간 vs 시뮬레이션 차이 |
|---|---|---|---|
| `Stock` | `StockInfo` | 대상 종목 마스터 정보 (`shcode`, `hname`, `expcode`, `etfgubun`, `gubun`) | 동일 |
| `RealData` | `RealS3_K3_Data` | 현재 들어온 체결 틱(또는 시뮬레이션 일봉) 데이터 | 시뮬레이션에서는 `chetime`이 `"yyyyMMdd"`, 실시간에서는 `"HHmmss"` |
| `DbContext` | `DumbTraderDbContext` | SQLite DB 컨텍스트 (호출당 생성/해제) | 동일 |
| `Logging` | `LoggingService` | `Logging.Log(string message)` 로깅 서비스 | 동일 |
| `StockDataService` | `IStockDataService` | 런타임 실제 객체는 `DumbTrader.Services.StockDataService` | 동일 (읽기 전용 사용 권장) |
| `IsSimulation` | `bool` | 시뮬레이션 여부 | `true`: 일봉 백테스트 / `false`: 실시간 틱 |
| `SeedMoney` | `int` | 초기 자본금(원) | 시뮬레이션 시 사용자 입력값 / 실시간 기본 `0` |
| `Context` | `Dictionary<string, object>` | 종목별 영속 상태 저장소 (틱/봉 간 데이터 유지) | 아래 `HasPosition` 주의사항 필독 |

#### `Stock` (`StockInfo`) 필드
- `Stock.shcode` (`string`): 6자리 종목코드 (예: `"005930"`)
- `Stock.hname` (`string`): 종목명 (예: `"삼성전자"`)
- `Stock.expcode` (`string`): 확장코드
- `Stock.etfgubun` (`string`): ETF 구분 (`"1"` = ETF)
- `Stock.gubun` (`string`): 시장 구분 (`"1"` = KOSPI, `"2"` = KOSDAQ)

#### `RealData` (`RealS3_K3_Data`) 전체 필드

| 필드 | 타입 | 의미 | 일봉 시뮬레이션 시 값 |
|---|---|---|---|
| `shcode` | `string` | 종목코드 (6자리) | 채워짐 |
| `chetime` | `string` | 실시간: 체결시각 `"HHmmss"` / 시뮬: 날짜 `"yyyyMMdd"` | `StockChartData.date` |
| `price` | `long` | 현재가(체결가) / 시뮬: 종가(원) | `close` |
| `open` | `long` | 당일 시가(원) | `open` |
| `high` | `long` | 당일 고가(원) | `high` |
| `low` | `long` | 당일 저가(원) | `low` |
| `volume` | `long` | 당일 누적거래량(주) | `jdiff_vol` |
| `value` | `long` | 당일 누적거래대금 | `value` |
| `sign` | `string` | 전일대비구분 (`"1"`상한 `"2"`상승 `"3"`보합 `"4"`하한 `"5"`하락) | `sign` |
| `change` | `long` | 전일대비 가격차(원) | `0` |
| `drate` | `float` | 등락률(%) | `0` |
| `opentime` / `hightime` / `lowtime` | `string` | 시가/고가/저가 시각 (`"HHmmss"`) | `""` |
| `cgubun` | `string` | 체결구분 (`"+"` 매수체결, `"-"` 매도체결) | `""` |
| `cvolume` | `long` | 직전 1건 체결량(주) | `0` |
| `mdvolume` / `msvolume` | `long` | 매도/매수 누적체결량 | `0` |
| `mdchecnt` / `mschecnt` | `long` | 매도/매수 누적체결건수 | `0` |
| `cpower` | `float` | 체결강도 (예: `125.4f` = 125.4%) | `0` |
| `w_avrg` | `long` | 당일 거래량 가중평균가(VWAP, 원) | `0` |
| `offerho` / `bidho` | `long` | 최우선 매도1호가 / 매수1호가(원) | `0` |
| `status` | `string` | 장 정보 코드 | `""` |
| `jnilvolume` | `long` | 전일 동시간대 거래량 | `0` |
| `exchname` | `string` | 거래소명 | `""` |

> **중요 — `Context`의 포지션·자본금 키와 수량 결정 방식**:
> - **시뮬레이션(`SimulationService`)**에서는 매 봉 실행 직전에 호스트가 아래 3개 키를 자동 주입합니다:
>   - `Context["HasPosition"]` (`bool`): 현재 보유 여부
>   - `Context["PositionQuantity"]` (`long`): 현재 보유 주수
>   - `Context["AvailableCapital"]` (`double`): 초기 자본금 + 누적 실현손익(현재 가용 현금)
> - **국내주식 수량 결정**: 전략이 반환한 `ScriptResult.Count`가 실제 매수/매도 주문 수량으로 그대로 반영됩니다(시뮬레이션 엔진이 가용 자본금으로 매수 가능한 최대 주수 한도 내에서 체결). 종가에서 반환된 `"BUY"`/`"SELL"` 신호는 **다음 봉 시가**에 체결됩니다.
> - **실시간(`StockDashboardViewModel.EvaluateTick`)**에서는 `strategy/stock/*.cs`가 **신호 전용**이므로 호스트가 `HasPosition`/`PositionQuantity`/`AvailableCapital`을 자동 갱신하지 않습니다. 실시간에서도 매수→매도 사이클과 수량을 추적하려면, `IsSimulation`일 때는 호스트 키를 읽고 실시간일 때는 자체 상태 키(예: `Context["My_LivePos"]`, `Context["My_LiveQty"]`)를 관리하는 패턴을 사용하세요.

#### 반환값 (`ScriptResult`)
```csharp
return new ScriptResult(
    Success: true,          // false면 오류로 기록
    Message: "BUY",         // 반드시 "BUY", "SELL", "HOLD" 중 하나 (대문자)
    Count: 1                // 수량 ("HOLD"일 때 0, "BUY"/"SELL"일 때 양수 정수)
)
{
    StockPriceLevels = levels,  // IReadOnlyList<StockStrategyPriceLevel> (선택)
    Traces = traces             // IReadOnlyList<StrategyTraceValue> (선택)
};
```

---

### 3.2 해외선물 개별 전략 (`strategy/ofuture/*.cs`)

#### 주입되는 전역 프로퍼티 (`OFutureStrategyGlobals`)

| 이름 | 타입 | 설명 |
|---|---|---|
| `Contract` | `OFutureContract` | 해외선물 계약 마스터 (`Symbol`, `Name`, `ExchangeCode`, `CurrencyCode`, `TickSize`, `TickValue`, `ContractValue`, `OpeningMargin`, `MaintenanceMargin` 등) |
| `RealData` | `OFutureRealData` | 실시간 OVC 체결 틱 또는 시뮬레이션/완성봉 데이터 |
| `DbContext` | `DumbTraderDbContext` | SQLite DB 컨텍스트 |
| `Logging` | `LoggingService` | `Logging.Log(string message)` |
| `IsSimulation` | `bool` | 시뮬레이션 여부 |
| `SeedMoney` | `double` | 자본금 (시뮬레이션 시 `초기자본 + 실현손익`, 실시간 `0`) |
| `SimulationDate` | `DateTime` | 현재 판단 기준 날짜 (`KoreaDate` → `OverseasDate` → `ReceivedAtUtc.Date`) |
| `CompletedBarIntervalMinutes` | `int?` | `0`: 일봉 / `1`,`5`,`10`: 분봉 / `null`: 실시간 틱 |
| `PositionSide` | `string` | 현재 포지션 방향: `"FLAT"`, `"LONG"`, `"SHORT"` (시뮬레이션/완성봉 페이퍼에서 자동 갱신) |
| `PositionQuantity` | `long` | 현재 보유 계약 수 (절댓값, `0` 이상) |
| `Context` | `Dictionary<string, object>` | 계약별 영속 상태 저장소 |

#### `Contract` (`OFutureContract`) 주요 필드
- `Symbol` (`string`): 종목코드 (예: `"NQH26"`, `"CLJ26"`)
- `Name`, `BaseProductCode`, `BaseProductName`, `ExchangeCode` (예: `"CME"`), `ExchangeName`, `CurrencyCode` (예: `"USD"`), `ProductCode`, `MaturityYear`, `MaturityMonth`, `ApplicationDate`
- `TickSize` (`double`): 최소 호가 단위 (예: `0.25`)
- `TickValue` (`double`): 1틱당 금액 (예: `5.0`)
- `ContractValue` (`double`), `OpeningMargin` (`double`, 개시증거금), `MaintenanceMargin` (`double`, 유지증거금)

#### `RealData` (`OFutureRealData`) 전체 필드
- `Symbol` (`string`), `SimulationIntervalMinutes` (`int?`)
- `OverseasDate` (`string`, `"yyyyMMdd"`), `KoreaDate` (`string`, `"yyyyMMdd"`)
- `TradeTime` (`string`, `"HHmmss"` 현지시각), `KoreaTradeTime` (`string`, `"HHmmss"` 한국시각)
- `Price` (`double`, 현재가/종가), `Open` (`double`), `High` (`double`), `Low` (`double`)
- `Change` (`double`), `ChangeSign` (`string`), `ChangeRate` (`double`)
- `TradeQuantity` (`long`, 체결량/봉거래량), `TotalQuantity` (`long`, 누적거래량)
- `TradeDirection` (`string`), `SellTradeQuantity` (`long`), `BuyTradeQuantity` (`long`)
- `ReceivedAtUtc` (`DateTime`)

#### 반환값 (`ScriptResult`)
```csharp
return new ScriptResult(
    Success: true,
    Message: "BUY", // 반드시 "BUY", "SELL", "HOLD" 중 하나 (그 외 문자열은 실행 실패 처리!)
    Count: 1        // 계약 수 ("HOLD"는 0, "BUY"/"SELL"은 1 이상)
)
{
    FuturePriceLevels = new OFuturePriceLevels(longEntry, shortEntry, exitBoundary), // 선택
    Traces = traces                                                                   // 선택
};
```
> **해외선물 포지션 전환 규칙 (`StrategyLedger`)**:
> - `PositionSide == "FLAT"`에서 `"BUY"` → 롱 진입, `"SELL"` → 숏 진입.
> - `PositionSide == "LONG"`에서 `"SELL"` → 롱 청산(`FLAT` 복귀). 같은 방향(`"BUY"`)은 무시됨.
> - `PositionSide == "SHORT"`에서 `"BUY"` → 숏 청산(`FLAT` 복귀). 스위칭(롱→숏)을 하려면 청산 봉 이후 다음 봉에서 새 진입 신호를 반환합니다.

---

### 3.3 AI 자율 운용 카탈로그 전략 (`strategy/supervisor/*.cs`)

`MarketSupervisor`가 실제 자동 주문에 사용하는 전략은 `strategy/supervisor/`에 위치하며 **`catalog.json`에 등록**되어야 합니다. Globals와 반환 타입이 위 두 방식과 완전히 다릅니다.

- **Globals**: `SupervisorScriptInput` (`Models/SupervisorScriptModels.cs`)
  - `Bars` (`SupervisorBar[]`): 완성된 분봉 배열 (`ClosedAt`, `Open`, `High`, `Low`, `Close`, `Volume`)
  - `LastPrice`, `TickSize`, `AveragePrice` (`decimal`)
  - `LongQuantity`, `ShortQuantity`, `SellableQuantity`, `PendingBuy`, `PendingSell` (`long`)
  - `CanEnterLong`, `CanEnterShort` (`bool`)
  - `BuyLimit`, `SellLimit` (`decimal`): 틱 단위 정렬 지정가
  - 헬퍼 메서드:
    - `EnterLong(decimal? stopLossPrice = null, decimal? trailingStopPercent = null, decimal allocationHint = 1.0m, string? tag = null)`
    - `EnterShort(decimal? stopLossPrice = null, decimal? trailingStopPercent = null, decimal allocationHint = 1.0m, string? tag = null)`
    - `ExitLong(long? quantity = null, string? tag = null)`
    - `ExitShort(long? quantity = null, string? tag = null)`
- **반환값**: `SupervisorScriptOrder?` (주문 없으면 `return null;`)
- **상세 가이드**: AI 자율 운용 카탈로그 전략(`SupervisorScriptInput`, `Trace(...)`, `PositionSizer`/`SupervisorOrderManager` 연동, `catalog.json` 규칙, 템플릿)의 전체 명세는 전용 매뉴얼 [supervisor/STRATEGY_GUIDE_FOR_AI.md](supervisor/STRATEGY_GUIDE_FOR_AI.md)를 참고하세요.

---

## 4. 차트 시각화 가이드 (신호 · 추세선 · 보조선 · 기호 · 배경 음영)

DumbTrader의 차트 엔진(`DumbTrader.Charts`)은 전략 스크립트가 반환한 `ScriptResult`의 **`Message` · `Traces` · `StockPriceLevels` / `FuturePriceLevels`**를 자동으로 캔들 차트 위에 렌더링합니다.

### 4.1 매수/매도 신호 기호 (자동 표시)
- `ScriptResult`에서 `Message == "BUY"` 또는 `"SELL"`을 반환하면 별도 코드 없이 차트 캔들 위에 **매수/매도 신호 마커(`BuySignal`/`SellSignal`)**가 자동 표시됩니다.
- 시뮬레이션에서는 다음 봉 시가 체결 시 **진입(`Entry`)/청산(`Exit`) 체결 마커**도 자동 추가되며, 마우스를 올리면 시각·종목·전략명·수량·가격·체결비용 툴팁이 표시됩니다.

### 4.2 `Traces` (`StrategyTraceValue`) — 4가지 차트 오버레이 API

`ScriptResult.Traces`에 `StrategyTraceValue` 목록을 반환하면 매 봉/매 틱의 시계열 오버레이가 차트에 누적 렌더링됩니다.

```csharp
public enum StrategyTraceKind { Line, Step, Condition, Band }

public sealed record StrategyTraceValue(
    string Series,            // 범례 및 시리즈 이름 (비어 있으면 무시됨)
    StrategyTraceKind Kind,   // 그리기 방식
    double? Value,            // 값 (null이면 해당 봉에서 생략/선 끊김)
    string? Detail = null     // 마우스 호버 시 툴팁에 함께 표시할 설명 텍스트
);
```

| `StrategyTraceKind` | 차트 렌더링 모양 | `Value` 의미 | 적합한 용도 |
|---|---|---|---|
| `Line` | **연속선** (두께 1.7px, 해시 기반 자동 색상) | **가격(원/포인트)** (`null`이면 선 끊김) | 이동평균선(SMA/EMA), VWAP, 볼린저 상·중·하단, 선형 추세선, 중심선 |
| `Step` | **계단식 수평선** (직전 값을 수평 유지 후 수직 이동) | **가격(원/포인트)** (`null`이면 끊김) | 돌파 기준가(Donchian 상단), 이탈 기준가, 박스 상/하단, ATR 추적 손절가, 목표가 |
| `Condition` | **7×7 사각 마커 기호** + 호버 툴팁 | 이벤트가 발생한 **가격 좌표** (`null`이면 안 찍힘!) | 상향 돌파, 하향 이탈, 골든/데드크로스, 시초가 돌파, 과매도 반전 캔들 포착 |
| `Band` | **차트 전체 높이 반투명 배경 음영(띠)** | **반드시 `1` 또는 `0` 또는 `null`** (`1` = 음영 ON) | 상승 추세 필터 구간, 진입 허용 시간대, RSI 과매도 구간, 변동성 수축(스퀴즈) 구간 |

#### ⚠️ 차트 시각화 핵심 규칙 (반드시 준수!)

1. **비가격 지표(RSI, 점수, MACD, 거래량 배수 등)를 절대 `Line`/`Step`/`Condition`의 `Value`로 넣지 마세요!**
   - 차트 엔진(`ChartSurface.Drawing.cs`)은 `Band`를 제외한 모든 `Trace`의 `Value`를 **가격 Y축 최소/최대 범위 계산에 자동 포함**합니다.
   - 예를 들어 주가가 70,000원인데 RSI 값 `28.5`를 `Line`으로 넣으면 Y축이 28.5원 ~ 70,000원으로 늘어나 캔들이 납작하게 찌그러집니다!
   - **올바른 방법**:
     - 상태/구간 표시 → `StrategyTraceKind.Band`에 `Value: condition ? 1 : 0`을 넣고, `Detail: $"RSI={rsi:F1}, Z={zScore:F2}"`에 수치를 기록하세요.
     - 이벤트 시점 표시 → `StrategyTraceKind.Condition`에 `Value: isEvent ? RealData.price : null` (현재 가격 좌표!)을 넣고, `Detail: $"RSI {rsi:F1} 과매도 반전"`으로 설명을 넣으세요.
2. **`Band`의 `Value`는 오직 `0`, `1`, `null`만 유효합니다.** 다른 숫자(`2`, `-1`, `0.5` 등)는 `IsValid` 검사에서 탈락해 차트에 그려지지 않습니다.
3. **`NaN` / `Infinity` 금지**: `double.IsFinite(val)`이 아닌 값은 무시됩니다. 나눗셈 시 분모 `0` 체크를 항상 넣으세요.
4. **시리즈 이름 일관성**: `Series` 문자열이 같아야 여러 봉에 걸쳐 하나의 선/띠로 이어집니다. 색상은 `(전략명 + "\n" + Series)`의 FNV-1a 해시로 다크/라이트 6색 팔레트에서 자동 배정됩니다.
5. **시각화 개수 절제**: 차트가 어지럽지 않도록 한 전략당 **`Line`/`Step`은 2~5개, `Band`는 1~2개, `Condition`은 1~2개**를 권장합니다. (DumbTrader 차트는 이미 EMA20, SMA50, SMA200, 거래량, MACD를 기본 지표 토글로 내장하고 있습니다.)

### 4.3 수평 가격 가이드선 (`StockPriceLevels` / `FuturePriceLevels`)

현재 시점의 핵심 매수/매도/손절 기준 가격을 차트 가로 전체에 라벨과 함께 수평선으로 띄웁니다.

- **국내주식 (`StockPriceLevels`)**:
  ```csharp
  var levels = new List<StockStrategyPriceLevel>
  {
      new("돌파 매수 >", entryHigh),
      new("이탈 손절 <", exitLow)
  };
  if (hasPosition && trailingStop > 0)
      levels.Add(new("추적 손절 <", trailingStop));
  ```
  - 차트 좌측 상단에 `"돌파 매수 > 75,400"` 형태로 수평선과 가격 라벨이 함께 그려집니다 (`Price > 0`인 항목만 표시).

- **해외선물 (`FuturePriceLevels`)**:
  ```csharp
  FuturePriceLevels = new OFuturePriceLevels(
      LongEntry: upperBreakout,     // 미보유 시 "Long entry >=" 수평선
      ShortEntry: lowerBreakout,    // 미보유 시 "Short entry <=" 수평선 (숏 색상)
      ExitBoundary: stopOrExitPrice // 보유 시 "Long exit <" 또는 "Short exit >" 수평선 (청산 색상)
  )
  ```
  - 포지션이 `0`이면 `LongEntry`와 `ShortEntry` 2줄이, 포지션 보유 중이면 `ExitBoundary` 1줄이 자동 전환되어 표시됩니다. 사용하지 않는 선은 `0` 또는 `double.NaN`으로 두면 숨겨집니다.

---

## 5. DB(`DumbTraderDbContext`) 전체 스키마 및 조회 가이드

스크립트에서는 전역 변수 `DbContext`를 통해 DumbTrader의 SQLite 데이터베이스(`dumbtrader.db`)의 모든 테이블을 조회할 수 있습니다.

### 5.1 전체 테이블(`DbSet`) 목록 및 상세 컬럼

#### ① `DbContext.StockChartDatas` (`StockChartData`) — 국내주식 일봉 차트 (가장 자주 사용)
- **PK**: `(shcode, date)`
- **원천**: Xing `t8410` (수정주가 반영)

| 컬럼명 | C# 타입 | 형식 / 설명 |
|---|---|---|
| `shcode` | `string` | 6자리 종목코드 (예: `"005930"`) |
| `date` | `string` | 거래일 **`"yyyyMMdd"`** (문자열 비교 가능: `string.Compare(x.date, "20260101") < 0`) |
| `open` / `high` / `low` / `close` | `long` | 시가 / 고가 / 저가 / 종가 (원) |
| `jdiff_vol` | `long` | 거래량 (주) |
| `value` | `long` | 거래대금 |
| `jongchk` / `rate` / `pricechk` / `ratevalue` | `long`/`float` | 수정주가 구분·비율 관련 |
| `sign` | `string` | 종가등락구분 (`"1"`상한 `"2"`상승 `"3"`보합 `"4"`하한 `"5"`하락) |
| `ReceivedAtUtc` | `DateTime?` | 수신 시각(UTC) |
| `SessionOpen` / `SessionClose` | `string?` | 장 시작/종료 시각 (`"090000"`, `"153000"`) |

#### ② `DbContext.StockMinuteBars` (`StockMinuteBar`) — 국내주식 1분봉
- **PK**: `(Symbol, TradeDate, TradeTime)` / 인덱스: `TradeDate`
- **용도**: 당일 및 최근 거래일 장중 1분봉 조회 (5분/10분/15분봉은 코드에서 `TradeTime` 버킷으로 집계 가능)

| 컬럼명 | C# 타입 | 형식 / 설명 |
|---|---|---|
| `Symbol` | `string` | 6자리 종목코드 |
| `TradeDate` | `string` | **`"yyyyMMdd"`** |
| `TradeTime` | `string` | **`"HHmm"`** (4자리! 예: `"0905"`, `"1430"`) |
| `Open` / `High` / `Low` / `Close` | `long` | 시가 / 고가 / 저가 / 종가 (원) |
| `Volume` | `long` | 1분 거래량 (주) |
| `IsServer` | `bool` | `true`: 서버 TR(`t1302`) 확정봉 / `false`: 실시간 틱 집계봉 |

#### ③ `DbContext.Stocks` (`StockInfo`) — 국내주식 전체 종목 마스터
- **PK**: `shcode`
- 컬럼: `shcode`, `hname`, `expcode`, `etfgubun` (`"1"`=ETF), `gubun` (`"1"`=KOSPI, `"2"`=KOSDAQ)

#### ④ `DbContext.RealS3K3Data` (`RealS3_K3_Data`) — 저장된 실시간 체결 데이터
- **PK**: `(shcode, chetime)`
- 컬럼: [3.1절 `RealS3_K3_Data` 표](#realdata-reals3_k3_data-전체-필드)와 동일

#### ⑤ `DbContext.StockLiveOrders` (`StockLiveOrder`) — 국내주식 실주문 원장
- **PK**: `IntentId` (`Guid`)
- 컬럼: `Account`, `TradeDate` (`"yyyyMMdd"`), `Symbol`, `Strategy`, `Side`, `DecisionUtc` (`DateTime`), `Quantity` (`long`), `LimitPrice` (`long`), `OrderNumber` (`long?`), `FilledQuantity` (`long`), `CancelledQuantity` (`long`), `AverageFillPrice` (`decimal`), `State` (`StockLiveOrderState`: `Submitting=0, NeedsReview=1, Accepted=2, PartiallyFilled=3, Filled=4, Cancelled=5, Rejected=6`)

#### ⑥ `DbContext.StockBrokerOrderEvents` (`StockBrokerOrderEvent`) — 증권사 실시간 주문·체결 이벤트
- **PK**: `(Account, TradeDate, Code, OrderNumber, ExecutionNumber)`
- 컬럼: `Account`, `TradeDate`, `Code` (`SC0`~`SC4`), `OrderNumber`, `OriginalOrderNumber`, `ExecutionNumber`, `Quantity`, `Price`, `Symbol`, `Side`

#### ⑦ `DbContext.Accounts` (`AccountInfo`) — 계좌 목록
- **PK**: `AccountNumber`
- 컬럼: `AccountNumber`, `AccountName`, `AccountDetailName`, `AccountNickname`

#### ⑧ `DbContext.OFutureDailyBars` (`OFutureDailyBar`) — 해외선물 일봉
- **PK**: `(Symbol, TradeDate)`
- **주의**: 일봉 조회 시 반드시 `x.SourceTrCode == "o3108" && x.QueryType == "0"` 필터를 거는 것이 정석입니다.

| 컬럼명 | C# 타입 | 형식 / 설명 |
|---|---|---|
| `Symbol` | `string` | 계약 코드 (예: `"NQH26"`) |
| `TradeDate` | `string` | **`"yyyyMMdd"`** |
| `SourceTrCode` | `string` | 기본 `"o3108"` |
| `QueryType` | `string` | `"0"`=일봉 |
| `Open` / `High` / `Low` / `Close` | `double` | 시가 / 고가 / 저가 / 종가 |
| `SourcePrice` / `Change` / `ChangeRate` | `double` | 기준가 / 전일대비 / 등락률 |
| `Volume` | `long` | 거래량 |
| `Sign` | `string` | 등락구분 |
| `ReceivedAtUtc` | `DateTime` | 수신 시각(UTC) |

#### ⑨ `DbContext.OFutureMinuteBars` (`OFutureMinuteBar`) — 해외선물 분봉
- **PK**: `(Symbol, IntervalMinutes, TradeDate, TradeTime)`

| 컬럼명 | C# 타입 | 형식 / 설명 |
|---|---|---|
| `Symbol` | `string` | 계약 코드 |
| `IntervalMinutes` | `int` | 분봉 주기 (`1`, `5`, `10` 등) |
| `TradeDate` | `string` | **`"yyyyMMdd"`** (거래소 현지 날짜) |
| `TradeTime` | `string` | **`"HHmmss"`** (6자리, 거래소 현지 시각) |
| `Open` / `High` / `Low` / `Close` | `double` | 시가 / 고가 / 저가 / 종가 |
| `Volume` | `long` | 거래량 |
| `ReceivedAtUtc` | `DateTime` | 수신 시각(UTC) |

#### ⑩ `DbContext.OFutureLatestTradeSnapshots` (`OFutureLatestTradeSnapshot`) — 해외선물 마지막 체결 스냅샷
- **PK**: `Symbol`
- 컬럼: `Symbol`, `OverseasDate`, `KoreaDate`, `TradeTime`, `KoreaTradeTime`, `Price`, `Change`, `ChangeSign`, `ChangeRate`, `Open`, `High`, `Low`, `TradeQuantity`, `TotalQuantity`, `TradeDirection`, `SellTradeQuantity`, `BuyTradeQuantity`, `ReceivedAtUtc`, `StoredAtUtc`

#### ⑪ `DbContext.OFutureContracts` (`OFutureContract`) & ⑫ `DbContext.OFutureMasterContracts` (`OFutureMasterContract`)
- **PK**: `Symbol`
- `OFutureContracts`는 관심계약, `OFutureMasterContracts`는 전체 마스터(`UpdatedAtUtc` 추가)입니다. 필드는 [3.2절 `OFutureContract`](#contract-ofuturecontract-주요-필드)와 동일합니다.

---

### 5.2 DB 조회 모범 패턴 (필수 규칙)

#### 패턴 1: 과거 일봉 최초 1회 로드 + 미래 참조 차단 + `Context` 캐싱
```csharp
// 시뮬레이션이면 봉 날짜("yyyyMMdd"), 실시간이면 오늘 날짜("yyyyMMdd")
var periodKey = IsSimulation && RealData.chetime?.Length == 8 && RealData.chetime.All(char.IsDigit)
    ? RealData.chetime
    : DateTime.Today.ToString("yyyyMMdd");

if (!Context.TryGetValue("DailyBars", out var cached) || cached is not List<StockChartData> dailyBars)
{
    // 반드시 periodKey보다 과거 데이터만 조회 (미래 참조/Look-ahead Bias 원천 차단!)
    dailyBars = DbContext.StockChartDatas
        .Where(x => x.shcode == Stock.shcode && string.Compare(x.date, periodKey) < 0)
        .OrderByDescending(x => x.date)
        .Take(260)
        .Select(x => new StockChartData
        {
            shcode = x.shcode, date = x.date,
            open = x.open, high = x.high, low = x.low, close = x.close,
            jdiff_vol = x.jdiff_vol, value = x.value, sign = x.sign
        })
        .ToList();
    dailyBars.Reverse(); // 시간 오름차순(과거 → 최신) 정렬
    Context["DailyBars"] = dailyBars;
}
```
> **왜 `.Select(x => new StockChartData { ... })`로 프로젝션하나요?**
> 1) `AsNoTracking()`을 쓸 수 없는 Roslyn 환경에서 EF Core 변경 추적 오버헤드를 완전히 없앱니다.
> 2) 호출이 끝난 뒤 `DbContext`가 `Dispose`되어도 `Context`에 안전하게 보관할 수 있습니다.

#### 패턴 2: 당일 국내주식 1분봉 조회 및 5분봉 집계 (실시간 전략)
```csharp
// 실시간 장중 1분봉을 5분봉으로 집계하는 예시
if (!IsSimulation)
{
    var today = DateTime.UtcNow.AddHours(9).ToString("yyyyMMdd");
    var rawMinutes = DbContext.StockMinuteBars
        .Where(b => b.Symbol == Stock.shcode && b.TradeDate == today)
        .OrderBy(b => b.TradeTime)
        .Select(b => new { b.TradeTime, b.Open, b.High, b.Low, b.Close, b.Volume })
        .ToList();

    var bars5m = rawMinutes
        .Where(b => b.TradeTime.Length >= 4 && b.Close > 0)
        .GroupBy(b =>
        {
            var hh = b.TradeTime.Substring(0, 2);
            var mm = int.TryParse(b.TradeTime.Substring(2, 2), out var m) ? (m / 5) * 5 : 0;
            return $"{hh}{mm:D2}";
        })
        .OrderBy(g => g.Key, StringComparer.Ordinal)
        .Select(g =>
        {
            var list = g.ToList();
            return (Bucket: g.Key, Open: list[0].Open, High: list.Max(x => x.High),
                    Low: list.Min(x => x.Low), Close: list[^1].Close, Volume: list.Sum(x => x.Volume));
        })
        .ToList();
}
```
> **성능 팁**: 실시간 틱마다 1분봉 테이블을 쿼리하지 말고, `Context["LastMinBucket"]`에 현재 `"HHmm"`을 기록해 **분이 바뀔 때만(1분에 1회)** DB를 다시 읽고, 같은 분 안에서는 마지막 봉만 `RealData.price`로 갱신하세요!

#### 패턴 3: 타 종목(벤치마크 ETF · 대장주 · 상관 계약) 교차 조회
```csharp
// 예: KODEX 200(069500)의 최근 20일 종가를 조회해 시장 추세 필터로 활용
var marketCloses = DbContext.StockChartDatas
    .Where(x => x.shcode == "069500" && string.Compare(x.date, periodKey) < 0)
    .OrderByDescending(x => x.date)
    .Take(20)
    .Select(x => (double)x.close)
    .ToList();
```
해외선물도 마찬가지로 `DbContext.OFutureDailyBars`나 `DbContext.OFutureMinuteBars`에서 다른 계약(예: `"ES..."`, `"NQ..."`)을 교차 조회할 수 있습니다.

#### 패턴 4: 해외선물 과거 분봉/일봉 조회
```csharp
var interval = CompletedBarIntervalMinutes ?? 0;
var barDate = RealData.OverseasDate;
var barTime = RealData.TradeTime;

if (interval == 0)
{
    var daily = DbContext.OFutureDailyBars
        .Where(x => x.Symbol == Contract.Symbol && x.SourceTrCode == "o3108" && x.QueryType == "0"
                 && string.Compare(x.TradeDate, barDate) < 0)
        .OrderByDescending(x => x.TradeDate)
        .Take(120)
        .Select(x => new { x.TradeDate, x.Open, x.High, x.Low, x.Close, x.Volume })
        .ToList();
    daily.Reverse();
}
else
{
    var minute = DbContext.OFutureMinuteBars
        .Where(x => x.Symbol == Contract.Symbol && x.IntervalMinutes == interval
                 && (string.Compare(x.TradeDate, barDate) < 0
                     || (x.TradeDate == barDate && string.Compare(x.TradeTime, barTime) < 0)))
        .OrderByDescending(x => x.TradeDate).ThenByDescending(x => x.TradeTime)
        .Take(120)
        .Select(x => new { x.TradeDate, x.TradeTime, x.Open, x.High, x.Low, x.Close, x.Volume })
        .ToList();
    minute.Reverse();
}
```

---

## 6. DumbTrader 메모리 데이터 접근 가이드

전략 스크립트가 DumbTrader 메모리에 있는 데이터를 사용하는 방법은 **3단계 계층**으로 나뉩니다.

### 6.1 1순위 (가장 안전·권장): `Context` 딕셔너리
- `Context` (`Dictionary<string, object>`)는 종목/계약별로 메모리에 유지되는 전용 상태 저장소입니다.
- 시뮬레이션에서는 실행 시작 시 새 딕셔너리가 생성되고, 실시간에서는 종목당 하나가 세션 내내 유지됩니다 (`ResetContext` 또는 전략 변경 시 초기화).
- 캔들 히스토리 버퍼, 계산된 지표(EMA, ATR, RSI), 직전 진입가, 진입 후 최고가/최저가, 당일 신호 횟수 등을 저장하세요.
- 키 이름 충돌을 막기 위해 전략 고유 접두사(예: `"MyVwap_Bars"`, `"MyVwap_EntryPrice"`)를 붙이는 것을 권장합니다.

### 6.2 2순위: Globals에 직접 주입된 메모리 객체
- **국내주식**: `Stock`, `RealData` (실시간 체결강도 `cpower`, 가중평균가 `w_avrg`, 매도/매수 1호가 `offerho`/`bidho`, 매수/매도 누적체결량 `msvolume`/`mdvolume`이 이미 들어있음!), `StockDataService`
  - `StockDataService`의 실제 타입은 `DumbTrader.Services.StockDataService`입니다. (`using DumbTrader.Services;` 후 `if (StockDataService is StockDataService sds)`)
- **해외선물**: `Contract` (틱 크기/가치/증거금), `RealData` (체결량/매수·매도체결량), `PositionSide`, `PositionQuantity`

### 6.3 3순위 (고급, 실시간 전용): `App.ServiceProvider`를 통한 싱글톤 메모리 서비스 조회

`DumbTrader.App.ServiceProvider`는 `public static IServiceProvider?`로 공개되어 있으므로 **실시간 실행 중(`!IsSimulation`)** 앱의 DI 컨테이너에 등록된 싱글톤 서비스의 메모리 캐시를 **읽기 전용**으로 조회할 수 있습니다.

> **⚠️ 컴파일 및 실행 필수 가드 규칙**:
> 1. **리플렉션으로 `ServiceProvider` 조회**: `DumbTrader.App`은 WPF `System.Windows.Application`을 상속하지만 Roslyn 스크립트 기본 참조에 `PresentationFramework`가 없습니다. 따라서 `DumbTrader.App.ServiceProvider`를 직접 쓰면 `CS0012` 컴파일 오류가 날 수 있으므로, 아래와 같이 **`typeof(ScriptResult).Assembly` 리플렉션으로 `IServiceProvider`를 꺼내야 안전하게 컴파일됩니다.**
> 2. **실시간 가드**: 시뮬레이션이나 단위 테스트에서는 `ServiceProvider`가 `null`이거나 현재 시점 데이터이므로 **반드시 `!IsSimulation`과 null 체크**를 거쳐야 합니다.
> 3. **읽기 전용 엄수**: 절대로 메모리 서비스의 상태 변경 메서드(구독/해제, TR 요청, 주문, 설정 저장 등)를 스크립트에서 호출하지 마세요. 순수 조회 메서드/프로퍼티만 사용하세요.

#### 조회 가능한 주요 메모리 서비스 (WPF 비의존, 안전하게 캐스팅 가능)

| 서비스 타입 (`DumbTrader.Services.*`) | 주요 메모리 읽기 API | 활용 예시 |
|---|---|---|
| `OFutureRealDataService` | `GetLatestOrderBook(symbol)` → `OFutureOrderBook?` (`AskPrices[5]`, `BidPrices[5]`, `AskSizes[5]`, `BidSizes[5]`, `TotalAskSize`, `TotalBidSize`)<br>`GetLatestTrade(symbol)` → `OFutureRealData?`<br>`Subscriptions` | 실시간 5단계 호가 잔량 불균형(매수잔량/매도잔량 비율), 스프레드 계산, 타 계약 실시간 가격 참조 |
| `OFutureDataService` | `GetChartData(symbol)` (메모리 캐시 일봉)<br>`GetMinuteChartData(symbol, interval)` (메모리 캐시 분봉)<br>`GetWatchlistQuotes()` (관심계약 일괄 시세·호가)<br>`GetDailyTradeData(symbol, "0")`<br>`Watchlist`, `Contracts` | DB 재조회 없이 메모리에 로드된 해외선물 분봉/일봉·관심계약 시세 즉시 참조 |
| `AccountService` | `CurrentAccount` (`AccountInfo?`), `GetAccounts()` | 현재 선택된 계좌 번호 확인 (DB `StockLiveOrders` 필터링 시 활용) |

> **참고**: `StrategyService.StrategyStocks`나 `StockDashboardViewModel.StockCards`는 WPF/ObservableCollection 타입을 노출하므로 기본 Roslyn 참조에서 컴파일 오류가 날 수 있습니다. 주식 관심종목·주문·분봉 정보는 전역 `Stock`, `RealData`, `DbContext`(`StockMinuteBars`, `StockChartDatas`, `StockLiveOrders`, `Stocks`)를 사용하는 것이 가장 안전합니다.

#### 실시간 해외선물 5호가 잔량 비율 읽기 예시 (컴파일 안전 패턴)
```csharp
double orderBookImbalance = 1.0;
if (!IsSimulation)
{
    var sp = typeof(ScriptResult).Assembly
        .GetType("DumbTrader.App")?
        .GetProperty("ServiceProvider")?
        .GetValue(null) as IServiceProvider;

    if (sp?.GetService(typeof(DumbTrader.Services.OFutureRealDataService))
        is DumbTrader.Services.OFutureRealDataService futureReal)
    {
        var book = futureReal.GetLatestOrderBook(Contract.Symbol);
        if (book is not null && book.TotalAskSize > 0)
        {
            orderBookImbalance = (double)book.TotalBidSize / book.TotalAskSize;
        }
    }
}
```

#### 실시간 국내주식 호가 스프레드 및 체결강도 활용 예시 (`RealData`에서 바로 가능!)
국내주식은 별도 서비스 조회 없이 `RealData` 자체에 이미 호가/수급 필드가 들어 있습니다.
```csharp
if (!IsSimulation && RealData.bidho > 0 && RealData.offerho >= RealData.bidho)
{
    var spreadPct = (double)(RealData.offerho - RealData.bidho) / RealData.bidho * 100.0;
    var cpower = RealData.cpower; // 체결강도 (100 이상이면 매수 우세)
    var vwap = RealData.w_avrg;   // 당일 가중평균가 (VWAP)
}
```

---

## 7. AI 자동 전략 작성 체크리스트

사람이 *"볼린저 밴드 하단 터치 후 RSI가 30 아래에서 반등할 때 사고, 중심선 도달하거나 3% 손절하면 팔아줘"*처럼 대략적인 전략 설명만 주었을 때, AI는 아래 항목을 빠짐없이 자동으로 구현해야 합니다.

1. **파일 첫머리 상세 주석 작성 (필수)**
   - [2.4절 규칙](#24-전략-파일-첫머리-상세-주석-규칙-필수)에 따라 전략명, 대상 시장, 진입/청산 조건, 사용 데이터(DB/실시간/메모리), 차트 시각화 항목, 주요 파라미터를 파일 최상단에 상세 주석으로 기재.
2. **시장과 폴더 확정**
   - 국내주식이면 `strategy/stock/<이름>.cs` (`StrategyGlobals`), 해외선물이면 `strategy/ofuture/<이름>.cs` (`OFutureStrategyGlobals`), AI 자율운용 자동주문용이면 `strategy/supervisor/<이름>.cs` (`SupervisorScriptInput` + `catalog.json`).
3. **과거 데이터 자동 조회 & 미래 참조 차단**
   - 전략에 필요한 봉 개수(예: 200일 이평이면 최소 220~260봉)만큼 `DbContext`에서 `periodKey` 미만 과거 데이터만 최초 1회 로드 → `Context`에 캐싱 → 같은 날짜/봉의 실시간 틱은 마지막 봉만 갱신.
4. **워밍업 및 방어 코드**
   - 가격 `<= 0`, `double.IsNaN`/`Infinity`, 데이터 개수 부족 시 즉시 `return new ScriptResult(true, "HOLD", 0);` 반환.
   - 나눗셈 분모가 `0`이 될 수 있는 모든 계산(표준편차, RSI 손실합, 평균거래량, 전일종가 등)에 0 방어, `DbContext`/`Logging` null 방어.
5. **중복 신호 방지 · 포지션 관리 · 수량 결정(포지션 사이징)**
   - 같은 봉/같은 날에 동일 신호가 연속 폭주하지 않도록 `LastSignalPeriod` 또는 크로스오버(직전 조건 미충족 → 현재 충족) 판정 적용.
   - 보유 중에는 진입가(`EntryPrice`)와 최고가/최저가(`PeakPrice`/`TroughPrice`)를 `Context`에 추적해 손절/익절/트레일링 스탑 계산.
   - **전략 내부 수량 결정**: 특별한 고정 주수 요구가 없다면 매수 시 `Context["AvailableCapital"]`(없으면 `SeedMoney`) × 투입 비율(예: `0.95`) ÷ 현재가로 주수를 계산해 `ScriptResult.Count`로 반환하고, 매도 시 `Context["PositionQuantity"]` 전량을 반환(실시간 `SeedMoney == 0` 환경은 기본 `1`주).
6. **차트 시각화 자동 포함 (필수!)**
   - **가격 지표선** (이평선, 볼린저 상·중·하단, VWAP, 켈트너 채널 등) → `StrategyTraceKind.Line`
   - **기준가·손절가·목표가** (돌파선, 박스 상/하단, 손절가, 트레일링 스탑, 목표가) → `StrategyTraceKind.Step` **+** `StockPriceLevels` (또는 `FuturePriceLevels`)
   - **필터·비가격 조건** (상승 추세 필터, RSI 과매도, 거래량 급증, 진입 허용 구간 등) → `StrategyTraceKind.Band` (`1` 또는 `0`, `Detail`에 실제 수치 포함)
   - **핵심 이벤트** (돌파 발생, 골든크로스, 반전 확인 등) → `StrategyTraceKind.Condition` (가격 좌표 또는 `null`, `Detail`에 사유 포함)
   - **다시 확인**: 비가격 수치(RSI, Z-Score, MACD, 점수 등)는 절대 `Line`/`Step`/`Condition`의 `Value`에 넣지 말 것!
7. **실시간/시뮬레이션 양쪽 호환**
   - `RealData.chetime` 포맷 차이(시뮬 `"yyyyMMdd"` vs 실시간 `"HHmmss"`) 처리.
   - `cpower`/`w_avrg`/`offerho`/`bidho` 등 실시간 전용 필드는 `!IsSimulation && 값 > 0` 조건에서만 필터링(시뮬레이션에서 0 때문에 진입이 영원히 막히지 않도록!).
   - 국내주식 실시간에서는 `Context["HasPosition"]`이 자동 주입되지 않으므로, `IsSimulation` 분기 또는 자체 포지션 상태 동기화 처리.
8. **절제된 로깅 & 컴파일 규칙 준수**
   - `Logging?.Log(...)`는 `BUY`/`SELL` 신호 시점에만 핵심 수치와 함께 1줄 출력.
   - `AsNoTracking()`/`ToListAsync()` 등 EF Core 확장 메서드와 `#r`/`#load` 지시문 절대 미사용.

---

## 8. 복사해 바로 쓰는 실전 템플릿

### 8.1 템플릿 A — 국내주식 일봉+실시간 겸용 전략 (`strategy/stock/*.cs`)

> 아래 템플릿은 **20일 볼린저 밴드 + RSI(14) + 50일 추세 필터 + 2 ATR 추적 손절** 예시로, DB 과거 일봉 1회 로드, 실시간 당일봉 갱신, 미래 참조 차단, 4종 `Traces`(`Line`/`Step`/`Condition`/`Band`), `StockPriceLevels`, 실시간 체결강도 보조 필터를 모두 포함합니다.

```csharp
/* ============================================================================
 * 전략명   : 국내주식 추세 필터 + 볼린저 하단 RSI 평균회귀 전략 (템플릿)
 * 대상     : 국내주식 (strategy/stock) · 실시간 틱 & 일봉 시뮬레이션 겸용
 * 개요     : 50일 상승 추세 내에서 20일 볼린저 하단 + RSI 과매도 구간 진입 후
 *            상단 도달/과매수 시 익절하고, 2 ATR 추적 손절로 리스크를 통제한다.
 * ----------------------------------------------------------------------------
 * [진입 조건 (BUY)]  현재가 > MA50 & 현재가 <= 볼린저하단*1.01 & RSI(14) <= 35 (+ 실시간 체결강도 >= 95)
 * [청산 조건 (SELL)] 현재가 >= 볼린저상단 또는 RSI >= 72 또는 (보유 중 최고가 - 2*ATR) 이탈
 * [사용 데이터]      DB StockChartDatas (최초 1회 120일 로드) + RealData
 * [차트 시각화]      Line(MA50, BB중심, BB하단), Step(ATR 손절가), Band(상승추세), Condition(매수/청산), Guide
 * ============================================================================ */
const int historyCapacity = 120;
const int trendPeriod = 50;
const int bbPeriod = 20;
const int rsiPeriod = 14;
const int atrPeriod = 14;
const double atrStopMult = 2.0;

// 1. 현재 판단 기준일 (시뮬레이션: RealData.chetime="yyyyMMdd", 실시간: 오늘 날짜)
var periodKey = IsSimulation &&
                RealData.chetime?.Length == 8 &&
                RealData.chetime.All(char.IsDigit)
    ? RealData.chetime
    : DateTime.UtcNow.AddHours(9).ToString("yyyyMMdd");

// 2. 최초 1회 DB에서 과거 일봉만 로드 (미래 데이터 참조 원천 차단)
const string keyPrefix = "TplStock_";
if (!Context.TryGetValue(keyPrefix + "Bars", out var barsObj) || barsObj is not List<StockChartData> bars)
{
    bars = DbContext.StockChartDatas
        .Where(x => x.shcode == Stock.shcode && string.Compare(x.date, periodKey) < 0)
        .OrderByDescending(x => x.date)
        .Take(historyCapacity)
        .Select(x => new StockChartData
        {
            shcode = x.shcode,
            date = x.date,
            open = x.open,
            high = x.high,
            low = x.low,
            close = x.close,
            jdiff_vol = x.jdiff_vol,
            value = x.value,
            sign = x.sign
        })
        .ToList();
    bars.Reverse();
    Context[keyPrefix + "Bars"] = bars;
    Context.Remove(keyPrefix + "LastPeriod");
}

// 3. 현재 틱/봉으로 최신 일봉 갱신
var price = RealData.price;
if (price <= 0)
    return new ScriptResult(true, "HOLD", 0);

var curOpen = RealData.open > 0 ? RealData.open : price;
var curHigh = RealData.high > 0 ? Math.Max(RealData.high, price) : price;
var curLow = RealData.low > 0 ? Math.Min(RealData.low, price) : price;
var curBar = new StockChartData
{
    shcode = Stock.shcode, date = periodKey,
    open = curOpen, high = curHigh, low = curLow, close = price,
    jdiff_vol = RealData.volume, value = RealData.value, sign = RealData.sign
};

var samePeriod = Context.TryGetValue(keyPrefix + "LastPeriod", out var lp) && lp is string s && s == periodKey;
if (samePeriod && bars.Count > 0)
    bars[bars.Count - 1] = curBar;
else
{
    bars.Add(curBar);
    Context[keyPrefix + "LastPeriod"] = periodKey;
}
while (bars.Count > historyCapacity) bars.RemoveAt(0);

if (bars.Count < trendPeriod)
    return new ScriptResult(true, "HOLD", 0);

// 4. 지표 계산 (이동평균, 볼린저 밴드, RSI, ATR)
var ma50 = bars.Skip(bars.Count - trendPeriod).Average(b => (double)b.close);
var bbWindow = bars.Skip(bars.Count - bbPeriod).Select(b => (double)b.close).ToList();
var bbMid = bbWindow.Average();
var bbStd = Math.Sqrt(bbWindow.Average(v => (v - bbMid) * (v - bbMid)));
var bbUpper = bbMid + 2.0 * bbStd;
var bbLower = bbMid - 2.0 * bbStd;

double gain = 0, loss = 0;
for (var i = bars.Count - rsiPeriod; i < bars.Count; i++)
{
    var diff = (double)(bars[i].close - bars[i - 1].close);
    if (diff > 0) gain += diff; else loss -= diff;
}
var rsi = loss == 0 ? (gain == 0 ? 50.0 : 100.0) : 100.0 - 100.0 / (1.0 + gain / loss);

var trs = new List<double>(atrPeriod);
for (var i = Math.Max(1, bars.Count - atrPeriod); i < bars.Count; i++)
{
    var hl = (double)(bars[i].high - bars[i].low);
    var hc = Math.Abs((double)bars[i].high - bars[i - 1].close);
    var lc = Math.Abs((double)bars[i].low - bars[i - 1].close);
    trs.Add(Math.Max(hl, Math.Max(hc, lc)));
}
var atr = trs.Count > 0 ? trs.Average() : 0.0;

// 5. 포지션 상태 파악 (시뮬레이션은 호스트 자동 주입, 실시간은 자체 추적)
var hasPosition = IsSimulation
    ? (Context.TryGetValue("HasPosition", out var hp) && hp is bool b && b)
    : (Context.TryGetValue(keyPrefix + "LivePos", out var lpPos) && lpPos is bool lb && lb);

var alreadySignaled = Context.TryGetValue(keyPrefix + "LastSig", out var ls) && ls is string lss && lss == periodKey;
var uptrend = price > ma50;

// 6. 차트 시각화 구성 (추세선, 보조선, 음영, 조건 기호)
var levels = new List<StockStrategyPriceLevel>
{
    new("볼린저 하단", bbLower),
    new("볼린저 중심", bbMid)
};
var traces = new List<StrategyTraceValue>
{
    new("이동평균(50)", StrategyTraceKind.Line, ma50),
    new("볼린저 중심(20)", StrategyTraceKind.Line, bbMid),
    new("볼린저 하단(2σ)", StrategyTraceKind.Line, bbLower),
    new("상승 추세 필터", StrategyTraceKind.Band, uptrend ? 1 : 0, $"RSI={rsi:F1}, ATR={atr:N0}")
};

// 7. 매도(보유 관리) 판단
if (hasPosition)
{
    var peak = Context.TryGetValue(keyPrefix + "Peak", out var pk) && pk is double d ? Math.Max(d, (double)price) : (double)price;
    Context[keyPrefix + "Peak"] = peak;
    var stopPrice = atr > 0 ? peak - atr * atrStopMult : ma50;
    levels.Add(new("ATR 손절 <", stopPrice));
    traces.Add(new("ATR 추적 손절가", StrategyTraceKind.Step, stopPrice));

    var hitTarget = price >= bbUpper || rsi >= 72.0;
    var hitStop = price < stopPrice;
    traces.Add(new("청산 조건", StrategyTraceKind.Condition, (hitTarget || hitStop) ? price : null,
        hitStop ? $"손절가({stopPrice:N0}) 이탈" : hitTarget ? $"목표 도달(RSI={rsi:F1})" : null));

    if (!alreadySignaled && (hitTarget || hitStop))
    {
        var sellQty = IsSimulation && Context.TryGetValue("PositionQuantity", out var qObj) && qObj is long sq && sq > 0
            ? (int)Math.Clamp(sq, 1L, int.MaxValue)
            : 1;
        Context[keyPrefix + "LastSig"] = periodKey;
        if (!IsSimulation) Context[keyPrefix + "LivePos"] = false;
        Logging?.Log($"[전략 매도] {Stock.shcode} {Stock.hname} · {sellQty}주 · 현재가={price:N0}, RSI={rsi:F1}, 손절가={stopPrice:N0}");
        return new ScriptResult(true, "SELL", sellQty) { StockPriceLevels = levels, Traces = traces };
    }
    return new ScriptResult(true, "HOLD", 0) { StockPriceLevels = levels, Traces = traces };
}

Context.Remove(keyPrefix + "Peak");

// 8. 매수 진입 판단 및 수량 계산 (실시간 체결강도 필터는 실시간에서만 적용)
var liveFlowOk = IsSimulation || RealData.cpower <= 0 || RealData.cpower >= 95f;
var buySignal = uptrend && price <= bbLower * 1.01 && rsi <= 35.0 && liveFlowOk;
traces.Add(new("과매도 매수 포착", StrategyTraceKind.Condition, buySignal ? price : null,
    buySignal ? $"RSI={rsi:F1}, 하단={bbLower:N0}" : null));

if (!alreadySignaled && buySignal)
{
    var availCap = Context.TryGetValue("AvailableCapital", out var cObj) && cObj is double c && double.IsFinite(c)
        ? c : (double)SeedMoney;
    var buyQty = availCap > 0
        ? (int)Math.Clamp((long)Math.Floor(availCap * 0.95 / price), availCap >= price ? 1L : 0L, int.MaxValue)
        : 1;
    if (buyQty > 0)
    {
        Context[keyPrefix + "LastSig"] = periodKey;
        if (!IsSimulation) Context[keyPrefix + "LivePos"] = true;
        Logging?.Log($"[전략 매수] {Stock.shcode} {Stock.hname} · {buyQty}주 · 현재가={price:N0}, RSI={rsi:F1}, BB하단={bbLower:N0}");
        return new ScriptResult(true, "BUY", buyQty) { StockPriceLevels = levels, Traces = traces };
    }
}

return new ScriptResult(true, "HOLD", 0) { StockPriceLevels = levels, Traces = traces };
```

---

### 8.2 템플릿 B — 해외선물 양방향(롱/숏) 전략 (`strategy/ofuture/*.cs`)

> 아래 템플릿은 **20봉 돈치안 돌파(롱/숏) + 10봉 반대 경계 청산 + `FuturePriceLevels` + `Traces` + 실시간 호가창 불균형 보조 정보** 예시입니다.

```csharp
/* ============================================================================
 * 전략명   : 해외선물 20봉 돈치안 채널 양방향 돌파 전략 (템플릿)
 * 대상     : 해외선물 (strategy/ofuture) · 일봉/분봉 시뮬레이션 & 실시간 겸용
 * 개요     : 직전 20봉 고점 돌파 시 롱, 저점 이탈 시 숏 진입 후 10봉 반대 경계로 청산한다.
 * ----------------------------------------------------------------------------
 * [진입 조건]    FLAT 상태에서 20봉 고점 상향 돌파(BUY) / 20봉 저점 하향 이탈(SELL)
 * [청산 조건]    LONG은 10봉 저점 이탈 시 SELL / SHORT은 10봉 고점 돌파 시 BUY
 * [사용 데이터]  DB OFutureDailyBars / OFutureMinuteBars (최초 1회 60봉 로드) + RealData
 * [차트 시각화]  Step(상단/하단 돌파선, 청산선), Line(중심선), Condition(돌파/이탈), FuturePriceLevels
 * ============================================================================ */
const int entryPeriod = 20;
const int exitPeriod = 10;
const int maxHistory = 60;
const string keyPrefix = "TplFut_";

var price = RealData.Price;
if (!double.IsFinite(price) || price <= 0)
    return new ScriptResult(true, "HOLD", 0);

// 1. 현재 봉 버킷 키 (일봉/분봉/실시간 틱 모두 호환)
var interval = CompletedBarIntervalMinutes ?? 0;
var barKey = interval == 0
    ? RealData.OverseasDate
    : $"{RealData.OverseasDate}_{RealData.TradeTime}";

// 2. 최초 1회 DB에서 과거 봉 로드 (미래 참조 차단)
if (!Context.TryGetValue(keyPrefix + "Bars", out var barsObj) || barsObj is not List<(double High, double Low, double Close)> bars)
{
    bars = new List<(double High, double Low, double Close)>();
    if (interval == 0)
    {
        var rows = DbContext.OFutureDailyBars
            .Where(x => x.Symbol == Contract.Symbol && x.SourceTrCode == "o3108" && x.QueryType == "0"
                     && string.Compare(x.TradeDate, RealData.OverseasDate) < 0)
            .OrderByDescending(x => x.TradeDate)
            .Take(maxHistory)
            .Select(x => new { x.High, x.Low, x.Close })
            .ToList();
        rows.Reverse();
        foreach (var r in rows) bars.Add((r.High, r.Low, r.Close));
    }
    else
    {
        var rows = DbContext.OFutureMinuteBars
            .Where(x => x.Symbol == Contract.Symbol && x.IntervalMinutes == interval
                     && (string.Compare(x.TradeDate, RealData.OverseasDate) < 0
                         || (x.TradeDate == RealData.OverseasDate && string.Compare(x.TradeTime, RealData.TradeTime) < 0)))
            .OrderByDescending(x => x.TradeDate).ThenByDescending(x => x.TradeTime)
            .Take(maxHistory)
            .Select(x => new { x.High, x.Low, x.Close })
            .ToList();
        rows.Reverse();
        foreach (var r in rows) bars.Add((r.High, r.Low, r.Close));
    }
    Context[keyPrefix + "Bars"] = bars;
    Context.Remove(keyPrefix + "LastKey");
}

// 3. 현재 봉 반영
var curHigh = RealData.High > 0 ? Math.Max(RealData.High, price) : price;
var curLow = RealData.Low > 0 ? Math.Min(RealData.Low, price) : price;
var sameBar = Context.TryGetValue(keyPrefix + "LastKey", out var lk) && lk is string s && s == barKey;
if (sameBar && bars.Count > 0)
    bars[bars.Count - 1] = (curHigh, curLow, price);
else
{
    bars.Add((curHigh, curLow, price));
    Context[keyPrefix + "LastKey"] = barKey;
}
while (bars.Count > maxHistory) bars.RemoveAt(0);

if (bars.Count < entryPeriod + 1)
    return new ScriptResult(true, "HOLD", 0);

// 4. 직전 봉들 기준 돌파/청산 채널 계산 (현재 봉 제외)
var prior = bars.Take(bars.Count - 1).ToList();
var longEntry = prior.Skip(prior.Count - entryPeriod).Max(b => b.High);
var shortEntry = prior.Skip(prior.Count - entryPeriod).Min(b => b.Low);
var longExit = prior.Skip(prior.Count - exitPeriod).Min(b => b.Low);
var shortExit = prior.Skip(prior.Count - exitPeriod).Max(b => b.High);
var midLine = (longEntry + shortEntry) * 0.5;

var exitBoundary = PositionSide == "LONG" ? longExit : PositionSide == "SHORT" ? shortExit : midLine;
var priceLevels = new OFuturePriceLevels(longEntry, shortEntry, exitBoundary);

var longBreak = price > longEntry;
var shortBreak = price < shortEntry;
var traces = new List<StrategyTraceValue>
{
    new("상단 돌파선(20)", StrategyTraceKind.Step, longEntry),
    new("하단 돌파선(20)", StrategyTraceKind.Step, shortEntry),
    new("중심선", StrategyTraceKind.Line, midLine),
    new("상단 돌파", StrategyTraceKind.Condition, longBreak ? price : null, longBreak ? $"종가 {price:G} > {longEntry:G}" : null),
    new("하단 이탈", StrategyTraceKind.Condition, shortBreak ? price : null, shortBreak ? $"종가 {price:G} < {shortEntry:G}" : null)
};

// 5. 포지션별 진입 / 청산 결정
var action = "HOLD";
if (PositionSide == "LONG")
{
    traces.Add(new("롱 청산선(10)", StrategyTraceKind.Step, longExit));
    if (price < longExit) action = "SELL";
}
else if (PositionSide == "SHORT")
{
    traces.Add(new("숏 청산선(10)", StrategyTraceKind.Step, shortExit));
    if (price > shortExit) action = "BUY";
}
else // FLAT
{
    if (longBreak) action = "BUY";
    else if (shortBreak) action = "SELL";
}

if (action != "HOLD")
    Logging.Log($"[해외선물 전략] {Contract.Symbol} · {action} · 가격={price:G}, 포지션={PositionSide}");

return new ScriptResult(true, action, action == "HOLD" ? 0 : 1)
{
    FuturePriceLevels = priceLevels,
    Traces = traces
};
```

---

### 8.3 템플릿 C — AI 자율 운용 카탈로그 전략 (`strategy/supervisor/*.cs`)

자동 주문 엔진(`MarketSupervisor`)용 전략을 추가할 때는 아래 형식으로 `.cs` 파일을 만들고 `strategy/supervisor/catalog.json`에 메타데이터(`id`, `file`, `label`, `regime`, `markets`, `intervalMinutes`, `directions`, `holdingSides`, `entryRule`, `exitRule`, `bestFor`, `avoidWhen`)를 함께 등록합니다.

```csharp
/* ============================================================================
 * 전략명   : 20봉 상단 돌파 자동주문 전략 (AI 카탈로그 템플릿)
 * 대상     : AI 자율 운용 카탈로그 (strategy/supervisor + catalog.json)
 * 개요     : 직전 20봉 최고가 돌파 시 매수 진입하고, 최근 5봉 저가 이탈 또는
 *            2.0% 트레일링 스탑으로 청산한다.
 * ----------------------------------------------------------------------------
 * [진입 조건]    미보유 & 미체결 없음 & 종가 > 직전 20봉 최고가
 * [청산 조건]    롱 보유 중 종가 < 직전 5봉 최저가 또는 트레일링 스탑 2.0%
 * [사용 데이터]  SupervisorScriptInput.Bars (최소 21봉)
 * ============================================================================ */
if (Bars.Length < 21 || PendingBuy > 0 || PendingSell > 0)
    return null;

var close = Bars[^1].Close;
var window = Bars.Skip(Bars.Length - 21).Take(20).ToArray();
var upper = window.Max(bar => bar.High);
var support = window.TakeLast(5).Min(bar => bar.Low);

if (LongQuantity > 0 && SellableQuantity > 0 && close < support)
    return ExitLong(tag: "my-strategy-exit");

if (CanEnterLong && LongQuantity == 0 && ShortQuantity == 0 && close > upper)
    return EnterLong(stopLossPrice: support, trailingStopPercent: 2.0m, allocationHint: 1.0m, tag: "my-strategy-entry");

return null;
```
