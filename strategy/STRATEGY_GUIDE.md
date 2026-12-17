# DumbTrader 사용자 전략 스크립트 작성 가이드

2026-12-17 · 국내주식과 해외선물 관심종목용 C# Roslyn 스크립트

## AI가 먼저 적용할 기본값

사용자의 설명을 **신호 조건 → 보유 상태 → 수량 → 청산 → 재진입** 순서로 명세한다. 사용자가 정한 규칙과 아래에서 보충한 가정을 파일 첫 주석과 답변에 구분해 쓴다. 아래 숫자는 신규 작성 기본값이다. 사용자가 바꾼 **주식 상세 / 해외선물 상세 → 설정** 값이 실행 시 상한이다.

### 프로그램이 강제하는 범위

- [사용자 전략 위험 정책](../Services/ManualRiskPolicy.cs)은 시장별로 저장되며 해당 시장의 모든 관심종목에 적용된다. 새 시뮬레이션은 시작 시 설정을 고정한다. 해외선물 상세 → 설정에서 페이퍼 초기 자본금(기본 100,000)과 공통 최대 계약 수(기본 1)를 저장한다. 시뮬레이션은 실행 화면의 초기 자본금을 쓰고 계약 상한은 두 설정 중 작은 값을 쓴다.
- 페이퍼는 관심계약마다 계약 통화로 독립 원장을 사용한다. 저장한 값은 다음 유효 틱 또는 완성봉 평가부터 적용하며 같은 세션의 보유량과 실현손익을 유지한다. 한도를 낮춰도 기존 포지션의 전량 청산을 막지 않는다. 같은 조건으로 비교하려면 시뮬레이션 초기 자본금과 최대 계약 수도 맞춘다.
- 스크립트가 진입 방향과 양의 요청 수량을 반환하면 호스트가 신호 가격과 다음 체결 가격에서 각각 한도를 검사한다. 초기 자본에 실현손익을 더하고 진입 비용, 왕복 비용, 손절 폭, 선물 증거금과 틱 가치를 반영한다. **스크립트가 더 적게 요청한 수량은 늘리지 않는다.** 샘플은 설정으로 수량을 계산하며 변동성에 따라 비중을 더 줄이는 전략도 있다.
- 추가 진입과 청산 체결 봉의 재진입은 차단한다. 양의 반대 신호 또는 원장 진입가 대비 설정 손절 폭에 도달하면 전량 청산을 요청한다. 시뮬레이션과 완성봉 전용 페이퍼는 봉 종가로, 틱 페이퍼는 유효 틱마다 판단한다. 스크립트는 더 일찍 청산할 수 있다. 손절 체결이나 실제 손실 상한은 보장되지 않는다.
- **주식 상세 → 설정**에서 페이퍼 초기 자본금(종목당 기본 50,000,000원)을 저장한다. 주식 대시보드에서 수신을 시작하면 선택한 사용자 전략을 체결 틱마다 실행한다. 신호 다음 유효 틱의 가격에 가상 체결하고 손절은 매 틱 확인한다. 청산한 1분봉 안에는 재진입할 수 없다. 저장한 한도와 자본금은 다음 틱부터 기존 포지션과 실현손익을 유지해 반영한다.
- 일반 해외선물 전략은 **OVC 틱 페이퍼**로 실행한다. 기존 샘플은 틱으로 현지 당일봉을 갱신한다. 신호 다음 유효 틱에서 가상 체결하며 매 틱 손절을 확인하고 청산한 1분봉에는 재진입하지 않는다. 완성봉 전용 파일은 지정 주기를 그대로 따른다. 실제 계좌 주문과 AI 자율 운용에는 적용되지 않는다.

### 수량을 정할 때 쓰는 공통 API

주식과 해외선물 스크립트 모두 읽기 전용 [`Risk`](../Services/ScriptRiskSettings.cs)를 받는다. 아래 기본값은 설정의 초기값이다. 스크립트에 숫자를 다시 고정하지 않는다.

| 사용법 | 의미 |
|---|---|
| `Risk.EntryQuantity(price, "BUY")` | 미보유 시 주식 매수 또는 선물 롱의 진입 가능 수량. 허용량 미만이면 0 |
| `Risk.EntryQuantity(price, "SELL")` | 미보유 시 선물 숏의 진입 가능 수량. 주식은 0 |
| `Risk.AllocationPercent`, `Risk.RiskPercent`, `Risk.StopPercent` | 투자·증거금 비중, 1회 예상 손실 한도, 손절 폭. 단위는 %이며 5는 5%다. |
| `Risk.MaxContracts` | 선물 계약 상한. 시뮬레이션에서는 실행 화면의 상한도 반영한다. |
| `Risk.PaperCapital`, `Risk.AvailableCapital`, `Risk.EntryPrice` | 페이퍼 초기 자본금, 현재 평가에 사용할 원장 자본, 현재 포지션의 체결 진입가(미보유 시 0) |

진입 조건이 충족된 다음 `EntryQuantity`를 호출한다. 0이면 `HOLD, 0`을 반환한다. 별도의 전략별 수량 제한이 있으면 더 작은 값만 사용한다. 청산은 이 함수를 거치지 않고 보유량을 사용한다. 고유의 익절·손절·ATR 조건은 그대로 유지하며 공통 보호 손절이 먼저 작동할 수도 있다. `SignalWindow.Stock`과 `SignalWindow.Future`를 사용하는 경우 마지막 인수로 `Risk`를 전달한다.

| 생략된 항목 | 적용할 규칙 |
|---|---|
| 실행 경로 | 관심종목 개인 전략은 국내주식 `stock`, 해외선물 `ofuture`를 사용한다. 신호와 요청 수량까지만 반환한다. 계좌 자동주문이 목적이면 [자율 운용 가이드](supervisor/STRATEGY_GUIDE_FOR_AI.md)를 적용한다. 새 전략을 실계좌에 연결하거나 자동매매를 켜지 않는다. |
| 기본 방향·주기 | 시장과 종목은 요청 또는 선택된 대상에서 확인한다. 주식은 현금 롱만, 선물도 숏을 명시한 경우에만 숏을 허용한다. 주기가 없으면 일봉 종가 기준으로 제안한다. 실시간 현재가를 일봉 종가로 대체하지 않는다. |
| 주식 진입 | 미보유 시 한 번만 진입한다. 판단 시점 기준 자본의 **5%** 이내, 손절까지 예상 손실은 **0.25%** 이내로 계산한다. 두 한도 중 작은 수량을 내림하고, 별도 수량 상한이 있으면 더 낮은 쪽을 적용한다. |
| 선물 진입 | 기본 최대 **1계약**. 개시증거금은 같은 통화 자본의 **5%** 이내, 1계약 손절 예상 손실은 **0.25%** 이내여야 한다. 계약월·통화·증거금·틱 크기·틱 가치가 불명확하면 신규 진입을 보류한다. |
| 청산·중복 | 보유 중에는 청산부터 판단한다. 별도 손절 규칙이 없으면 진입 기준가 대비 불리한 방향 **2%**를 예시로 두고 신호 시 고정한다. 사용자 청산 조건이나 손절 중 먼저 확인된 조건에서 전량 청산을 요청한다. 물타기·추가 진입·같은 봉 재진입·즉시 반전은 기본 금지다. |
| 데이터 부족 | 잔액·포지션·손절 거리·가격·필수 이력이 잘못됐거나 한도상 1단위 미만이면 신규 신호는 `HOLD, 0`이다. 1주로 올리거나 초기 자본으로 복원하지 않는다. 진입용 필터나 예산 부족으로 이미 가능한 청산을 막지 않는다. |

### 페이퍼 거래 저장과 초기화

- [페이퍼 원장](../Services/PaperJournal.cs)은 시장·종목 코드·전략 파일별로 구분한다. 해외선물은 완성봉 주기도 구분한다. 같은 파일의 내용을 바꾸면 기존 원장을 이어 쓰므로 완전히 다른 전략은 별도 파일로 저장하거나 원장을 먼저 초기화한다.
- 신호와 체결 시점에 보유 수량, 진입가, 비용, 실현손익과 거래 내역을 로컬 SQLite에 함께 저장한다. 재시작하면 해당 원장을 복원한다. 과거 신호를 재주문하지 않는다. 임의의 스크립트 메모리와 주식 미체결 대기 신호는 복원하지 않는다. 스크립트는 최초 실행부터 보유 중일 수 있으므로 새 진입보다 기존 포지션 관리를 우선한다.
- 상세 화면의 **설정 → 페이퍼 원장 및 거래 내역**에서 원장을 선택하고 새로고침해 확인한다. 차트는 최근 2,000개 신호·체결 중 차트 기간에 해당하는 내역을 보여준다. **페이퍼 원장 초기화**를 확인하면 선택한 원장의 포지션·손익·거래 내역만 삭제한다. 위험 설정, 시뮬레이션, 실제 계좌는 유지한다. 초기화 후 새 거래를 원하지 않으면 먼저 수신을 중지한다.

### 수량을 계산하는 방법

- `C`는 미보유 시점의 시뮬레이션 또는 페이퍼 원장 자본이다. 종목별 원장은 독립적이며 여러 종목의 현금을 합산해 관리하지 않는다. 실제 계좌의 주문 가능 현금은 제공되지 않는다.
- 예를 들어 기본 설정에서 자본 1,000만 원, 기준가 5만 원, 손절가 4만 9천 원이면 비용 전 한도는 투자 비중 기준 10주, 손실 예산 기준 25주다. 작은 값인 10주가 상한이다. 실행할 때는 비율을 직접 넣지 말고 설정과 비용을 반영하는 `Risk.EntryQuantity`를 호출한다.
- 선물은 `ceil(abs(P − S) / TickSize) × TickValue + 1계약 왕복비용`을 위험 예산과 비교한다. 증거금은 손실 한도가 아니다. 가격·비용·환산 단위를 섞지 않는다.
- `BUY`·`SELL`에는 **양의 int 수량**, `HOLD`에는 **0**을 넣는다. 매도 수량의 기준은 확인된 보유량이다. 신호 수량과 체결 수량은 다를 수 있다. 시뮬레이터는 다음 거래 가능 봉 시가와 비용·자본 한도를 반영하므로 갭에 따라 비중과 손실이 달라진다. 시가에서 한도가 줄면 체결 수량도 줄거나 0이 된다.
- 예를 들어 “20일 고점을 돌파하면 사고 5일 저점을 깨면 팔아줘”라면 당일을 제외한 20개 완성 일봉의 최고가와 5개 최저가를 계산한다. 미보유일 때만 상단 돌파를 검사하고 보유 중에는 하단 이탈과 손절을 검사한다. 기간·돌파 기준·엄격한 부등호·수량 산식·비용·초기화 규칙을 코드와 함께 제시한다.

**납품 전 최소 검증**은 정상 진입, 한 주도 못 사는 경우, 자본 0, 동일 봉 반복, 신호 후 미체결, 축소 체결, 보유 중 청산, 이력 부족과 시각 역행이다. 실행하지 않은 검증은 미검증으로 밝힌다.

코드 기준은 [주식 실행기](../Services/StrategyService.cs), [주식 시뮬레이터](../Services/SimulationService.cs), [선물 실행기](../Services/OFutureStrategyService.cs), [선물 시뮬레이터](../Services/OFutureSimulationService.cs), [체결 원장](../Services/StrategyEvaluationService.cs)이다.

---

## 목차

1. [전략 폴더 구조와 3가지 전략 유형](#1-전략-폴더-구조와-3가지-전략-유형)
2. [Roslyn 스크립트 실행 환경 및 필수 제약사항](#2-roslyn-스크립트-실행-환경-및-필수-제약사항)
3. [전략 유형별 Globals · 반환값 API 명세](#3-전략-유형별-globals--반환값-api-명세)
   - [3.1 국내주식 개별 전략 (`strategy/stock/*.cs`)](#31-국내주식-개별-전략-strategystockcs)
   - [3.2 해외선물 개별 전략 (`strategy/ofuture/*.cs`)](#32-해외선물-개별-전략-strategyofuturecs)
   - [3.3 AI 자율 운용 카탈로그 전략 (`strategy/supervisor/*.cs`)](#33-ai-자율-운용-카탈로그-전략-strategysupervisorcs)
4. [차트 시각화 가이드 (신호 · 추세선 · 보조선 · 기호 · 배경 음영)](#4-차트-시각화-가이드-신호--추세선--보조선--기호--배경-음영)
5. [스크립트의 DB 조회 범위](#5-스크립트의-db-조회-범위)
6. [DumbTrader 메모리 데이터 접근 가이드](#6-dumbtrader-메모리-데이터-접근-가이드)
7. [AI 자동 전략 작성 체크리스트](#7-ai-자동-전략-작성-체크리스트)
8. [복사해 바로 쓰는 실전 템플릿](#8-복사해-바로-쓰는-실전-템플릿)

---

## 1. 전략 폴더 구조와 3가지 전략 유형

DumbTrader는 목적에 따라 `strategy/` 아래 3개의 하위 폴더를 사용합니다. 전략을 작성하기 전에 먼저 어떤 폴더에 들어갈 전략인지 확인하세요.

| 폴더 | 대상 | 실행 시점 | Globals 타입 | 반환 타입 | 주문 여부 |
|---|---|---|---|---|---|
| `strategy/stock/*.cs` | 국내주식 관심종목 | S3_/K3_ 틱 또는 일봉 시뮬레이션 | `StrategyGlobals` | `ScriptResult` | 신호·차트·모의 원장 |
| `strategy/ofuture/*.cs` | 해외선물 관심계약 | OVC 틱 또는 완성봉 페이퍼·시뮬레이션 | `OFutureStrategyGlobals` | `ScriptResult` | 신호·페이퍼 |
| `strategy/supervisor/*.cs` | 자율 운용 완성봉 | 배정 후 완성봉 평가 | `SupervisorScriptInput` | `SupervisorScriptOrder?` | 호스트 승인 후 주문 가능 |

별도 경로인 `supervisor/realtime/*.cs`는 단타용 단일 방향 식이다. `ScriptResult`를 반환하지 않는다. [단타 규칙](supervisor/STRATEGY_GUIDE_FOR_AI.md)을 확인한다. 대기열 포화·동시 실행 방지로 틱이 생략될 수 있어 호출 횟수를 체결 건수로 간주하지 않는다.

### 파일 배치 및 이름 규칙
- **UI 자동 인식**: `strategy/stock/` 또는 `strategy/ofuture/` 폴더에 `*.cs` 파일을 넣으면 각 상세 화면의 전략 선택 드롭다운에 자동 표시됩니다.
  - 실행 중인 앱은 빌드 출력 폴더(`AppContext.BaseDirectory\strategy\...`)를 읽습니다. 프로젝트 소스(`DumbTrader\strategy\...`)에 파일을 추가하면 빌드 시 자동 복사(`PreserveNewest`)되며, 앱 재빌드 없이 바로 테스트하려면 실행 폴더의 `strategy\`에도 동일 파일을 배치하세요.
- **예약 접두사 금지**: `supervisor_<id>.cs` 이름은 AI 카탈로그 시뮬레이션용 예약 형식이므로 일반 전략 파일명으로 사용하지 마세요.
- **해외선물 완성봉 전용 파일명 규칙 (선택)**:
  - `daily_<SYMBOL>.cs`: 일봉 완성 시점에 실행되는 페이퍼 전략 (`CompletedBarIntervalMinutes == 0`)
  - `minute10_<SYMBOL>.cs`: 10분봉 완성 시점에 실행되는 페이퍼 전략 (`CompletedBarIntervalMinutes == 10`)
  - 일반 파일명은 OVC 틱 페이퍼용이다. 시뮬레이션은 선택한 봉을 사용한다. [StrategySourceFiles](../Services/StrategySourceFiles.cs)의 유효한 `<파일>.cs.strategy.json`이 있으면 해외선물에서 파일명보다 우선하며 종목과 완성봉 주기(0·1·10)를 고정한다. 국내주식에서도 대상 종목 일치를 검사한다. 메타데이터를 임의로 만들지 않는다.

---

## 2. Roslyn 스크립트 실행 환경 및 필수 제약사항

개별 전략은 [RoslynScriptRunner](../Services/RoslynScriptRunner.cs)의 `CSharpScript.Create<object>`로 실행한다. 아래 ‘금지’는 생성 코드의 작성 규칙이다. 일반 스크립트 실행기는 격리된 보안 환경을 제공하지 않는다. 사용자 입력의 매매 규칙만 구현하고 파일·네트워크·프로세스·리플렉션·직접 주문 호출을 넣지 않는다.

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
2. `#r`, `#load`, `#line`을 사용하지 않는다. 외부 패키지나 참조를 임의로 추가하지 않는다.
3. **실행 시간 제한(Timeout)**:
   - 실시간 틱 실행 (`stock`, `ofuture` live, `supervisor`): **5초**
   - 해외선물 시뮬레이션/완성봉 실행은 **20초**다. 시간 제한은 컴파일 후 시작하는 협조적 취소이므로 무한 루프를 안전하게 중단한다고 가정하지 않는다.
   - 종목당 실시간 대기열은 최대 256틱이며 동시 워커는 2슬롯(`StockStrategyWorkQueue`)이므로, **매 틱마다 DB를 반복 조회하면 지연됩니다. 최초 1회만 DB에서 과거 봉을 읽어 `Context`에 저장하고 이후 틱은 메모리에서만 증분 갱신하세요.**
4. **DB 쓰기 금지**: `DbContext`는 읽기 전용으로만 사용하세요(`Add`, `Remove`, `SaveChanges` 호출 금지).
5. **로깅 과다 출력 금지**: `Logging.Log(...)`는 UI 로그창(최근 500건)에 표시되므로 **매 틱마다 호출하지 말고 `BUY`/`SELL` 신호 발생 또는 중요 상태 전환 시에만 호출**하세요.
6. 컴파일 캐시 키는 Globals 타입과 소스 해시다. 시뮬레이션과 이미 배정된 전략은 소스 스냅샷을 사용할 수 있으므로 변경 후 다시 로드해 확인한다.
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
7. **수량과 가정**. 기준 자본·투입률·위험률·비용·상한·매도량·미체결 처리와 사용자가 지정하지 않은 기본값을 명시한다.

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
 *  - 보유 중이면 당일 진입 후에도 청산 허용. 청산 후 당일 재진입 금지.
 *  - 현재가가 20일선 하향 이탈 또는 14일 ATR 기반 2.2배 추적 손절가 이탈
 *
 * [수량과 기본 가정]
 *  - 진입은 자본 5%와 손절 위험 0.25% 중 작은 수량으로 내림. 비용 포함 1주 미만이면 대기.
 *  - 청산은 확인된 보유량. 실시간은 페이퍼 원장의 자본·보유량을 사용.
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
| `SeedMoney` | `int` | 초기 자본금(원) | 시뮬레이션 초기 자본 / 실시간은 설정한 페이퍼 초기 자본 |
| `Context` | `Dictionary<string, object>` | 종목별 메모리 상태 | 재시작 후 보존되지 않음 |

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
> - **일봉 시뮬레이션과 실시간 페이퍼** 모두 스크립트 실행 직전에 호스트가 아래 키를 갱신한다.
>   - `Context["HasPosition"]` (`bool`): 현재 보유 여부
>   - `Context["PositionQuantity"]` (`long`): 현재 보유 주수
>   - `Context["AvailableCapital"]` (`double`)은 `max(0, 초기자본 + 누적 실현손익)`이다. 보유 평가액·미체결 예약액을 반영한 주문 가능 현금으로 간주하지 않는다.
> - `Count`는 요청량이다. [BarExecution](../Services/Performance/BarExecution.cs)과 `StrategyLedger.Fill`은 다음 거래 가능 봉 시가에서 비용·자금·수량 한도를 적용한다. 주식 공매도와 같은 방향 증액은 처리하지 않는다. **양의 반대 신호는 기존 보유 전량을 청산**한다. 부분 매도나 당일 반전을 지원한다고 설명하지 않는다. 마지막 봉 신호는 미체결로 남을 수 있다.
> - [주식 페이퍼 원장](../Services/TickPaperSession.cs)은 `Context["PaperEntryPrice"]`에 실제 가상 체결가(`double`, 미보유 시 0)를 추가한다. 신호만으로 보유량을 직접 변경하지 않는다. 날짜 변경 또는 수신 중지 후 재개 시 이전 대기 신호를 이월하지 않는다. 재시작하거나 같은 전략을 다시 선택하면 저장된 원장에서 위 키를 다시 채운다. 실계좌 주문은 전송하지 않는다.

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
| `SeedMoney` | `double` | 시뮬레이션과 페이퍼 각각의 초기 자본금 + 해당 원장의 실현손익 |
| `SimulationDate` | `DateTime` | 현재 판단 기준 날짜 (`KoreaDate` → `OverseasDate` → `ReceivedAtUtc.Date`) |
| `CompletedBarIntervalMinutes` | `int?` | `0`: 일봉 / `1`,`5`,`10`: 분봉 / `null`: 실시간 틱 |
| `PositionSide` | `string` | 현재 포지션 방향: `"FLAT"`, `"LONG"`, `"SHORT"` (시뮬레이션과 두 가지 페이퍼 경로 모두 자동 갱신) |
| `PositionQuantity` | `long` | 현재 보유 계약 수 (절댓값, `0` 이상) |
| `Context` | `Dictionary<string, object>` | 계약별 메모리 상태. 재시작 시 소실 |

해외선물에서 `IsSimulation == false`이면 `CompletedBarIntervalMinutes`가 null일 때 [OVC 틱 페이퍼](../Services/TickPaperSession.cs), 숫자일 때 [완성봉 페이퍼](../Services/OFutureCompletedBarStrategy.cs)다. 두 경로 모두 원장의 방향과 수량을 사용한다. 체결 가격은 실시간 수신가와 시뮬레이션의 다음 거래 가능 봉 시가가 다를 수 있다.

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

완성봉용 자율 운용 스크립트는 `strategy/supervisor/catalog.json`에 등록한다. 두 상세 화면의 전략 목록은 사용자 스크립트 전용이며 `supervisor_<id>.cs`는 제외한다. 해당 파일을 복사하여 실시간 개별 전략으로 실행하지 않는다.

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
- 호스트의 위험 검사를 통과한 `BUY` 또는 `SELL` 신호에 **매수/매도 신호 마커(`BuySignal`/`SellSignal`)**가 표시됩니다. 주식 및 일반 OVC 페이퍼는 다음 유효 틱에서 실제로 가상 체결된 경우에만 진입·청산 마커가 추가됩니다. 스크립트가 직접 그리는 `Traces`는 체결 증거로 사용할 수 없습니다.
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

## 5. 스크립트의 DB 조회 범위

개별 전략에는 [DumbTraderDbContext](../Services/DumbTraderDbContext.cs)가 주입된다. 아래 목록은 해당 컨텍스트의 공개 `DbSet`이다. 호스트의 통합 시세 저장소, AI 운용 기록, 계좌 서비스까지 같은 방식으로 사용할 수 있다고 가정하지 않는다. 매매 판단에는 필요한 시세 데이터만 읽는다.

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

이 절은 필요할 때만 사용하는 부분 코드다. `DbContext`에서 보이는 현재 DB 전체는 과거 판단 시점에 알려진 자료와 다를 수 있다. 종목·계약월·거래 세션·봉 마감·수신 시각을 확인한다. 당시 버전이 입증되지 않는 데이터는 엄밀한 시점 재현 근거로 쓰지 않는다. 주문 원장·계좌 정보는 전략 입력에서 제외한다.

#### 패턴 1: 과거 일봉 최초 1회 로드 + 미래 참조 차단 + `Context` 캐싱
```csharp
var periodKey = IsSimulation ? RealData.chetime : DateTime.UtcNow.AddHours(9).ToString("yyyyMMdd");
if (!DateTime.TryParseExact(periodKey, "yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture,
    System.Globalization.DateTimeStyles.None, out _)) return new ScriptResult(true, "HOLD", 0);
// 첫 로드 이후에는 다음 판단 전까지 완성된 봉만 추가하고 오래된 항목을 제거한다.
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
if (!IsSimulation && DateTime.TryParseExact(RealData.chetime, "HHmmss",
    System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var tickAt))
{
    var today = DateTime.UtcNow.AddHours(9).ToString("yyyyMMdd");
    var cutoff = tickAt.Hour * 60 + tickAt.Minute;
    var rawMinutes = DbContext.StockMinuteBars
        .Where(b => b.Symbol == Stock.shcode && b.TradeDate == today)
        .OrderBy(b => b.TradeTime)
        .Select(b => new { b.TradeTime, b.Open, b.High, b.Low, b.Close, b.Volume })
        .ToList();
    var bars5m = rawMinutes
        .Where(b => b.Low > 0 && b.High >= Math.Max(b.Open, b.Close) &&
            b.Low <= Math.Min(b.Open, b.Close) && b.Volume >= 0)
        .Select(b => (Bar: b, Minute: DateTime.TryParseExact(b.TradeTime, "HHmm",
            System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None,
            out var tm) ? tm.Hour * 60 + tm.Minute : -1))
        .Where(x => x.Minute >= 0 && x.Minute < cutoff)
        .GroupBy(x => x.Minute / 5)
        .Where(g => g.Count() == 5 && g.Select(x => x.Minute).Distinct().Count() == 5)
        .OrderBy(g => g.Key)
        .Select(g => (StartMinute: g.Key * 5, Open: g.First().Bar.Open,
            High: g.Max(x => x.Bar.High), Low: g.Min(x => x.Bar.Low),
            Close: g.Last().Bar.Close, Volume: g.Sum(x => (decimal)x.Bar.Volume)))
        .ToList();
}
```
정규장 단일 세션의 `HHmm` 시작 시각 예시다. 예외 개장·휴장·휴식 구간은 별도로 확인한다. 완성봉은 틱으로 덮어쓰지 않는다. 마지막으로 처리한 5분 구간 키를 저장하고 구간 전환 시만 읽는다. 호스트의 [LocalMarketReader](../Services/MarketData/LocalMarketReader.cs)는 세션 단위로 집계하지만 개별 스크립트의 Globals에는 그 서비스가 없다.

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
if (CompletedBarIntervalMinutes is not int interval) return new ScriptResult(true, "HOLD", 0);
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

입력은 주입된 객체와 전략 전용 메모리를 우선한다.

### 6.1 1순위 (가장 안전·권장): `Context` 딕셔너리
- `Context` (`Dictionary<string, object>`)는 종목/계약별로 메모리에 유지되는 전용 상태 저장소입니다.
- 시뮬레이션에서는 실행 시작 시 새 딕셔너리가 생성되고, 실시간에서는 종목당 하나가 세션 내내 유지됩니다 (`ResetContext` 또는 전략 변경 시 초기화).
- 캔들 히스토리 버퍼, 계산된 지표(EMA, ATR, RSI), 직전 진입가, 진입 후 최고가/최저가, 당일 신호 횟수 등을 저장하세요.
- 키 이름 충돌을 막기 위해 전략 고유 접두사(예: `"MyVwap_Bars"`, `"MyVwap_EntryPrice"`)를 붙이는 것을 권장합니다.

### 6.2 2순위: Globals에 직접 주입된 메모리 객체
- **국내주식**: `Stock`, `RealData` (실시간 체결강도 `cpower`, 가중평균가 `w_avrg`, 매도/매수 1호가 `offerho`/`bidho`, 매수/매도 누적체결량 `msvolume`/`mdvolume`이 이미 들어있음!), `StockDataService`
  - `StockDataService`를 이용해 구독·조회·주문을 유발하지 않는다.
- **해외선물**: `Contract` (틱 크기/가치/증거금), `RealData` (체결량/매수·매도체결량), `PositionSide`, `PositionQuantity`

### 6.3 추가 데이터가 필요할 때

스크립트가 앱 DI 컨테이너를 탐색하거나 계좌·주문 원장, UI 객체를 직접 읽지 않게 한다. 과거 재현에 필요한 추가 시세가 제공되지 않으면 누락된 입력과 이에 따른 진입 보류 조건을 설명한다. 시세를 임의로 만들지 않는다.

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
   - 신규 진입은 `Risk.EntryQuantity(price, action)`으로 수량을 계산하고 청산 시 원장 보유량을 사용한다.
6. **차트 시각화 자동 포함 (필수!)**
   - **가격 지표선** (이평선, 볼린저 상·중·하단, VWAP, 켈트너 채널 등) → `StrategyTraceKind.Line`
   - **기준가·손절가·목표가** (돌파선, 박스 상/하단, 손절가, 트레일링 스탑, 목표가) → `StrategyTraceKind.Step` **+** `StockPriceLevels` (또는 `FuturePriceLevels`)
   - **필터·비가격 조건** (상승 추세 필터, RSI 과매도, 거래량 급증, 진입 허용 구간 등) → `StrategyTraceKind.Band` (`1` 또는 `0`, `Detail`에 실제 수치 포함)
   - **핵심 이벤트** (돌파 발생, 골든크로스, 반전 확인 등) → `StrategyTraceKind.Condition` (가격 좌표 또는 `null`, `Detail`에 사유 포함)
   - **다시 확인**: 비가격 수치(RSI, Z-Score, MACD, 점수 등)는 절대 `Line`/`Step`/`Condition`의 `Value`에 넣지 말 것!
7. **실시간/시뮬레이션 양쪽 호환**
   - `RealData.chetime` 포맷 차이(시뮬 `"yyyyMMdd"` vs 실시간 `"HHmmss"`) 처리.
   - `cpower`/`w_avrg`/`offerho`/`bidho` 등 실시간 전용 필드는 `!IsSimulation && 값 > 0` 조건에서만 필터링(시뮬레이션에서 0 때문에 진입이 영원히 막히지 않도록!).
   - 국내주식은 시뮬레이션과 페이퍼 모두 매번 호스트의 보유량과 자본을 확인한다.
8. **절제된 로깅 & 컴파일 규칙 준수**
   - `Logging?.Log(...)`는 `BUY`/`SELL` 신호 시점에만 핵심 수치와 함께 1줄 출력.
   - `AsNoTracking()`/`ToListAsync()` 등 EF Core 확장 메서드와 `#r`/`#load` 지시문 절대 미사용.

---

## 8. 복사해 바로 쓰는 실전 템플릿

### 8.1 국내주식 일봉 돌파와 수량 계산

[주식 기본 구현](../Services/SimulationService.cs)의 일봉 입력을 사용한다. 과거 봉은 첫 호출부터 순서대로 쌓으므로 최초 20봉은 준비 기간이다. 장중 돌파를 명시한 경우에만 아래 `intraday`를 켜고 주식 상세에서 페이퍼 자본금을 설정한다. 이때는 하루의 첫 틱부터 관찰해야 한다. 일봉 종가 신호와 장중 돌파의 결과를 동일하게 해석하지 않는다.

```csharp
/*
 * 국내주식 · 직전 20일 고점 돌파 롱 / 직전 5일 저점 이탈 또는 설정 손절
 * 일봉 시뮬레이션과 실시간 페이퍼 모두 원장 보유 수량을 사용.
 * 수량과 공통 보호 손절은 설정 기준이다. 전략 고유의 5일 저점 청산을 유지한다.
 * 같은 날 재진입 금지. Step은 돌파선과 청산선, Condition은 신호 위치.
 */
const bool intraday = false;
const string key = "Break20.v1.";
var hold = new ScriptResult(true, "HOLD", 0);
if (RealData.price <= 0 || (!IsSimulation && !intraday)) return hold;
var price = (double)RealData.price;
var stamp = IsSimulation ? RealData.chetime :
    DateTime.UtcNow.AddHours(9).ToString("yyyyMMdd") + RealData.chetime;
if (!DateTime.TryParseExact(stamp, IsSimulation ? "yyyyMMdd" : "yyyyMMddHHmmss",
    System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var at))
    return hold;
if (Context.TryGetValue(key+"time", out var prev) && prev is DateTime last &&
    (at < last || (IsSimulation && at == last))) return hold;
Context[key+"time"] = at;

if (!Context.TryGetValue("PositionQuantity", out var raw) || raw is not long qty ||
    qty < 0 || qty > int.MaxValue) return hold;
double capital = Context.TryGetValue("AvailableCapital", out var money) && money is double available
    ? available : 0;

if (!Context.TryGetValue(key+"days", out var data) ||
    data is not List<(DateTime Day, double High, double Low)> days)
{
    days = new List<(DateTime Day, double High, double Low)>();
    Context[key+"days"] = days;
}
var same = days.Count > 0 && days[^1].Day == at.Date;
var prior = days.Take(days.Count - (same ? 1 : 0)).TakeLast(20).ToArray();
var high = (double)RealData.high;
var low = (double)RealData.low;
var validBar = low > 0 && low <= price && price <= high && RealData.volume > 0;
if (validBar)
{
    if (same) days[^1] = (at.Date, high, low);
    else days.Add((at.Date, high, low));
    if (days.Count > 21) days.RemoveAt(0);
}
var upper = prior.Length == 20 ? prior.Max(x => x.High) : 0;
var floor = prior.Length >= 5 ? prior.TakeLast(5).Min(x => x.Low) : 0;
if (qty > 0 && Risk.EntryPrice > 0)
    floor = Math.Max(floor, Risk.EntryPrice * (1 - Risk.StopPercent / 100));
var traces = new List<StrategyTraceValue>();
if (upper > 0) traces.Add(new("돌파선", StrategyTraceKind.Step, upper));
if (floor > 0) traces.Add(new("청산선", StrategyTraceKind.Step, floor));
var action = "HOLD";
var count = 0;
if (qty > 0 && price <= floor)
{
    action = "SELL";
    count = (int)qty;
}
else if (qty == 0 && validBar && upper > 0 && price > upper &&
    double.IsFinite(capital) && capital > 0 &&
    (!Context.TryGetValue(key+"signalDay", out var d) || !Equals(d, at.Date)))
{
    count = Risk.EntryQuantity(price, "BUY");
    if (count > 0) action = "BUY";
}
if (count > 0)
{
    Context[key+"signalDay"] = at.Date;
    traces.Add(new(action, StrategyTraceKind.Condition, price, $"{count}주"));
}
return new ScriptResult(true, action, count) { Traces = traces };
```

실시간에서 20거래일을 기다리지 않으려면 5.2절 패턴 1로 전일까지의 일봉을 한 번 읽어 `days`를 초기화한다. 신호 후 미체결이면 `PositionQuantity`는 0이다. 보호 손절선은 원장 체결가 기준이다.

### 8.2 해외선물 완성봉 예시

이 예제는 완성봉 전용으로 일반 틱에서는 대기한다. 일반 틱과 완성봉을 모두 지원하려면 [main01.cs](ofuture/main01.cs)처럼 같은 현지 거래일의 틱을 같은 일봉으로 갱신한다. 기본은 롱이며 숏은 요청이 있을 때만 켠다.

```csharp
/*
 * 해외선물 · 직전 20봉 종가 범위 돌파, 반대 경계 또는 설정 손절
 * 완성봉 20개 준비. 설정에 따른 계약 수, 증거금, 예상 손실 한도 적용. 같은 봉 재진입 금지.
 * Context에 계약·주기별 종가를 저장하고 Step으로 경계를 표시한다.
 */
const bool allowShort = false;
var hold = new ScriptResult(true, "HOLD", 0);
var price = RealData.Price;
if (CompletedBarIntervalMinutes is not int width || !double.IsFinite(price) || price <= 0 ||
    Contract.Symbol != RealData.Symbol || PositionQuantity < 0 || PositionQuantity > int.MaxValue)
    return hold;
var stamp = RealData.OverseasDate + (width == 0 ? "000000" : RealData.TradeTime);
if (!DateTime.TryParseExact(stamp, "yyyyMMddHHmmss", System.Globalization.CultureInfo.InvariantCulture,
    System.Globalization.DateTimeStyles.None, out var time)) return hold;
var k = $"Channel.v1.{Contract.Symbol}.{width}.";
if (Context.TryGetValue(k+"time", out var last) && last is DateTime t && t >= time) return hold;
Context[k+"time"] = time;
if (!Context.TryGetValue(k+"bars", out var raw) || raw is not List<double> closes)
{
    closes = new List<double>();
    Context[k+"bars"] = closes;
}
var ready = closes.Count == 20;
var top = ready ? closes.Max() : 0;
var bottom = ready ? closes.Min() : 0;
if (ready) closes.RemoveAt(0);
closes.Add(price);
var traces = new List<StrategyTraceValue>();
if (ready)
{
    traces.Add(new("상단", StrategyTraceKind.Step, top));
    traces.Add(new("하단", StrategyTraceKind.Step, bottom));
}
var action = "HOLD";
var count = 0;
if (PositionQuantity > 0)
{
    var stop = Risk.EntryPrice * (1 + (PositionSide == "LONG" ? -1 : 1) * Risk.StopPercent / 100);
    if (PositionSide == "LONG" && (price <= stop || (ready && price < bottom))) action = "SELL";
    if (PositionSide == "SHORT" && ((stop > 0 && price >= stop) || (ready && price > top))) action = "BUY";
    if (action != "HOLD") count = (int)PositionQuantity;
}
else if (PositionSide == "FLAT" && ready && (price > top || (allowShort && price < bottom)))
{
    var direction = price > top ? "BUY" : "SELL";
    count = Risk.EntryQuantity(price, direction);
    if (count > 0) action = direction;
}
if (count > 0) traces.Add(new(action, StrategyTraceKind.Condition, price));
return new ScriptResult(true, action, count) { Traces = traces };
```

### 8.3 자율 운용 스크립트

완성봉용 롱·숏·보유 관리 전체 코드는 [카탈로그 가이드 8절](supervisor/STRATEGY_GUIDE_FOR_AI.md#8-복사해-바로-쓰는-실전-템플릿-3종)에 있고 등록 절차는 같은 문서 6절에 있다. 위 예시의 `Context`, `ScriptResult`, 가상 수량을 이 경로에 복사하지 않는다.
