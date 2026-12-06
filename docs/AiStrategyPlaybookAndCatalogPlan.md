# AI 전략 카탈로그 고도화 및 행동 원칙(Playbook) 설계

## 1. 배경 및 문제 정의

현재 DumbTrader의 AI 자율 운용(`MarketSupervisor` + `CodexSupervisorAnalyst`)은 `strategy/supervisor/catalog.json`과 8개의 실행 스크립트(`.cs`)를 기반으로 동작합니다.  
실행 엔진은 단순·명확한 룰을 통해 과적합을 방지하고 빠른 의사결정을 수행하도록 설계되어 있으나, **`medium` 등급 등 추론 강도가 낮거나 중간 수준인 LLM 모델**을 사용할 때 다음 두 가지 한계가 존재합니다.

1. **AI가 각 전략의 실제 매매 규칙을 모름**
   - `CodexSupervisorAnalyst.PlanAsync`가 프롬프트에 전달하는 `Strategies` 객체(`SupervisorStrategy`)에는 `Id`, `Label`, `Regime`, `Markets`, `IntervalMinutes`, `Directions`, `HoldingSides`만 포함되어 있습니다.
   - AI는 각 전략 파일(`Breakout.cs`, `PullbackLong.cs`, `Range.cs` 등)이 내부적으로 어떤 가격 조건(예: 20봉 고가 돌파, 5/20봉 이평 정배열, 5봉 저가 손절, 2.2% 트레일링 스탑 등)을 사용하는지 알지 못한 채 이름과 국면 라벨만으로 전략을 선택해야 합니다.
2. **체계적인 행동 원칙(Playbook) 부재**
   - 현재 프롬프트에는 국면별 전략 매칭 가이드 4줄만 존재하며, 스프레드 과다, 단기 급등 추격 금지, 유동성/거래대금 미달 필터, 장 초반/장 마감 직전 리스크 관리, 보유 포지션 방어 전환 기준 등 명시적 규칙이 부족합니다.
   - `medium` 추론 모델은 모호한 원칙에서 일관된 `watch`(관망) vs 진입 판단을 내리기 어렵고, 결과적으로 과도한 관망 또는 무리한 추격 매수 전략 배정이 발생할 수 있습니다.

---

## 2. 설계 목표

1. **전략 투명성 확보 (`catalog.json` 확장)**
   - 각 전략의 진입 조건(`EntryRule`), 청산/손절 조건(`ExitRule`), 적합한 수치 조건(`BestFor`), 사용 회피 조건(`AvoidWhen`)을 구조화된 필드로 기술하여 AI가 전략의 성격을 정확히 이해하고 선택하게 합니다.
2. **명시적 행동 원칙(Playbook) 도입**
   - `CodexSupervisorAnalyst` 프롬프트에 시장/시간대/유동성/포지션 상태별 **체크리스트형 행동 원칙**을 포함해, 낮은 추론 강도에서도 일관되고 보수적인 의사결정을 유도합니다.
3. **실전형 카탈로그 보강 (선택적 확장)**
   - 기존 8개 전략을 유지하면서, 필요 시 장중 수급/변동성 기반 전략(예: 거래량 동반 VWAP 지지, 변동성 수축 돌파, 당일 청산 전용 등)을 추가할 수 있는 확장 규칙을 정의합니다.
4. **하위 호환성 유지**
   - `SupervisorCatalog`와 `MarketSupervisorView` 카탈로그 표시는 기존 JSON 필드를 그대로 호환하면서 신규 선택 필드를 지원합니다.

---

## 3. 현행 카탈로그 전략 로직 요약 (AI 전달 기준)

| 전략 ID | 파일 | 봉 주기 | 핵심 진입 조건 | 핵심 청산/손절 조건 |
|---|---|---:|---|---|
| `opening-breakout` | `OpeningBreakout.cs` | 5분 | 직전 8봉 고가 돌파 + 거래량 직전 8봉 평균 1.1배 이상 | 직전 4봉 저가 이탈 / 트레일링 1.8% |
| `trend-long` | `TrendLong.cs` | 10분 | 종가 > 5이평 > 20이평 정배열 | 종가 < 20이평 또는 5이평 < 20이평 / 트레일링 2.5% |
| `pullback-long` | `PullbackLong.cs` | 5분 | 5이평 >= 20이평 상승 중 직전봉 저가가 5이평 부근까지 눌린 뒤 직전봉 고가 돌파 | 20이평 -0.8% 이탈 또는 5봉 저가 이탈 / 트레일링 2.0% |
| `breakout` | `Breakout.cs` | 10분 | 직전 20봉 고가 돌파 | 직전 5봉 저가 이탈 / 트레일링 2.2% |
| `range` | `Range.cs` | 10분 | 직전 20봉 박스권 하단 20% 구간 진입 (최소 폭 > 4틱) | 박스 하단 이탈 또는 상단 20% 도달 익절 / 트레일링 1.8% |
| `defensive` | `Defensive.cs` | 5분 | 신규 진입 없음 (보유 전용) | 종가 < 5봉 평균 또는 평단가 이탈 시 즉시 청산 |
| `trend-short` | `TrendShort.cs` | 10분 | (해외선물) 종가 < 5이평 < 20이평 역배열 | 종가 > 20이평 또는 5이평 > 20이평 / 트레일링 2.5% |
| `breakout-short` | `BreakoutShort.cs` | 5분 | (해외선물) 직전 20봉 저가 하향 이탈 | 직전 5봉 고가 돌파 / 트레일링 2.2% |

---

## 4. 상세 설계

### 4.1 `SupervisorModels.cs` 및 `catalog.json` 스키마 확장

- **모델 변경 (`Services/MarketSupervisor/SupervisorModels.cs`)**
  `SupervisorStrategy` 레코드에 선택적(nullable/default) 설명 필드를 추가합니다.
  ```csharp
  internal sealed record SupervisorStrategy(
      string Id,
      string File,
      string Label,
      string Regime,
      string[] Markets,
      int IntervalMinutes,
      string[] Directions,
      string[] HoldingSides,
      string? EntryRule = null,
      string? ExitRule = null,
      string? BestFor = null,
      string? AvoidWhen = null);
  ```
- **`catalog.json` 작성 예시**
  - `entryRule`: 실제 `.cs` 파일의 진입 조건을 1문장으로 요약
  - `exitRule`: 손절/트레일링/익절 기준 요약
  - `bestFor`: `MarketRegimeAnalyzer` 출력값(`Regime`, `RangePositionPct`, `BoxWidthPct`, `VolumeRatio`, `AtrPct`) 기준의 권장 조건
  - `avoidWhen`: 사용하면 안 되는 함정 상황(예: 당일 +15% 이상 급등 후 고점 추격, 박스폭 2% 미만 초협소 횡보 등)

### 4.2 `CodexSupervisorAnalyst.cs` 행동 원칙(Playbook) 프롬프트 설계

프롬프트는 **`medium` 모델이 바로 따라갈 수 있도록 5단계 의사결정 체크리스트**로 구조화합니다.

1. **1단계: 시장·유동성 필터 (진입 전 필수 컷)**
   - 스프레드(`SpreadPct`)가 과도하거나 호가 공백이 큰 종목은 신규 진입(`buy`/`short`) 금지 → `watch`
   - 거래대금/거래량 배수가 극도로 낮고 당일 변동성이 죽은 종목은 `watch`
   - 시간대 가드: 국내주식 장 마감 직전(15:10 이후) 등 추세가 이어지기 어려운 시간대에는 신규 진입을 보수적으로 제한 (보유 관리만 수행)
2. **2단계: 기존 보유 포지션 우선 점검**
   - `Position`에 보유 수량이 있으면 신규 후보보다 **보유 종목 보호**를 최우선으로 평가
   - `Regime`이 `Weakness`/`TrendDown`으로 전환되었거나 단기 악재 공시/뉴스가 확인되면 즉시 `sell` + `defensive` 배정
   - 상승 추세·눌림목이 유효하면 기존 전략 또는 `hold` 유지
3. **3단계: 국면(Regime) × 전략 적합성 매칭**
   - `OpeningBreakout`: 장 초반 수급 급증 + 단기 고점 돌파 시
   - `Breakout`: 20봉 박스 상단 돌파 직후 (단, 이미 20봉 위치가 95%를 넘겨 이격이 과도하거나 당일 +15% 이상 과열 시 추격 대신 `pullback-long` 또는 `watch`)
   - `PullbackLong`: `TrendUp` / `Pullback` 국면에서 급등 후 5이평 부근 눌림목 확인 시
   - `TrendLong`: 완만한 정배열 추세 초입~중반
   - `Range`: `Range` 국면이고 박스 폭이 충분(`BoxWidthPct >= 3%`)하며 하단 부근일 때만 허용
4. **4단계: 근거(Evidence) 검증 규칙**
   - `buy`/`short`를 선택할 때는 반드시 `SupportsEntry == true`인 `market/...` 또는 `tr/...` 근거를 인용
   - 단순 뉴스만으로 시세·국면 확인 없이 진입하지 않음
   - 판단이 애매하거나 근거가 상충하면 억지로 고르지 말고 `watch` (`StrategyId: null`) 선택
5. **5단계: 토큰 효율 유지**
   - `Candidates`에 이미 `Quote`와 `Regime`(일봉/분봉 기반 정량 국면)이 포함되어 있으므로, 꼭 필요한 소수 유망 종목에 대해서만 `run_tr`(분봉/호가 상세 조회)을 호출하고 라운드 낭비를 줄임

### 4.3 `MarketSupervisorView` 카탈로그 탭 UI 보완 (선택)

- `MarketSupervisorView.xaml`의 `전략 카탈로그` 탭 `DataGrid`에 상세 설명 열 또는 행 선택 시 하단 상세 패널(`진입 규칙`, `청산 규칙`, `권장/회피 조건`)을 표시하여, 사용자가 어떤 전략이 어떤 조건으로 작동하는지 화면에서 바로 확인할 수 있게 합니다.

---

## 5. 구현 단계 및 검증 계획

1. `SupervisorModels.cs`의 `SupervisorStrategy`에 4개 메타데이터 필드(`EntryRule`, `ExitRule`, `BestFor`, `AvoidWhen`) 추가
2. `strategy/supervisor/catalog.json`의 8개 전략 항목에 실제 `.cs` 로직과 일치하는 상세 규칙 기입
3. `CodexSupervisorAnalyst.cs` 프롬프트를 Playbook 체크리스트 구조로 개선
4. `MarketSupervisorView.xaml` / `.cs`의 카탈로그 탭에 진입/청산/회피 조건 표시 추가
5. **검증**:
   - `SupervisorCatalog` 로드 및 기존 `MarketRead.Tests.exe`, `MarketRead.Tests.exe --xing-queries` 전체 통과 확인
   - 실제 `medium` 모델로 분석 1회 실행 시 `Reason`과 전략 선택이 Playbook 기준(과열 추격 회피, 약세 시 `defensive` 전환 등)에 부합하는지 확인
