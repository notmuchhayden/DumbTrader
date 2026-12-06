# AI 운용 `AI 추론 로그` 탭 추가 설계

## 1. 배경 및 문제 정의

현재 `AI 운용` 화면([MarketSupervisorView.xaml](file:///D:/Works/CSharp/DumbTrader/Views/MarketSupervisorView.xaml))에는 `운용 현황`, `전략 카탈로그`, `설정` 3개의 탭만 존재합니다.  
반면 [CodexSupervisorAnalyst.cs](file:///D:/Works/CSharp/DumbTrader/Services/MarketSupervisor/CodexSupervisorAnalyst.cs) 내부에서는 매 분석 사이클(`PlanAsync`)마다 최대 8라운드(`round = 0..7`) 동안 `codex-cli`를 호출하며 다음과 같은 단계적 추론·도구 사용이 일어납니다.

- 초기 후보 추출(`movers`, `OpenDART`, `GDELT`, `MarketRegimeAnalyzer`)
- 라운드별 `codex-cli` 호출 결과 (`Action`: `search_news`, `open_source`, `search_tr`, `describe_tr`, `run_tr`, `finish`)
- 중간 경고(`OpenDART 키 미설정`, 조회 실패, 타임아웃 등)
- 최종 `Selections`(종목별 `Direction`, `StrategyId`, `Reason`, `EvidenceIds`)

현재는 이 과정이 화면에 남지 않아, 사용자는 **"AI가 이번 사이클에서 왜 이 종목을 골랐는지 / 어떤 TR이나 뉴스를 조회했는지 / 왜 중간에 실패했는지"**를 실시간으로 추적하기 어렵습니다.

---

## 2. 설계 목표

1. **AI 추론 과정의 실시간 가시화**
   - `AI 운용` 화면에 **`AI 추론 로그`** 탭을 추가해, 매 분석 사이클(국내주식 / 해외선물)의 시작·라운드 진행·도구 호출·경고·최종 결론을 시간순으로 확인할 수 있게 합니다.
2. **구조화된 로그 기록 (Codex CLI 스키마 기반)**
   - `CodexStrategyGenerator.ExecuteAsync`는 `--output-schema`로 구조화된 JSON(`ToolStep`)을 반환하므로, LLM 비공개 사고 원문 대신 **매 라운드의 에이전트 의사결정 스텝, 조회 파라미터, 반환 요약, 소요 시간, 최종 판단 사유**를 읽기 쉽게 구조화해 기록합니다.
3. **메모리·성능 안정성**
   - UI 스레드 블로킹 없이 비동기 안전 컬렉션/링 버퍼로 최근 N건(예: 최근 200개 분석 사이클 또는 최근 1,000개 로그 엔트리)만 유지하고, 필요 시 파일 로그(`LocalApplicationData\DumbTrader\supervisor\reasoning.log`)로도 추적 가능하게 합니다.

---

## 3. 데이터 모델 설계

`Services/MarketSupervisor/SupervisorModels.cs`(또는 전용 `SupervisorReasoningLog.cs`)에 다음 불변 레코드를 정의합니다.

```csharp
internal sealed record AiReasoningStepLog(
    int Round,
    DateTimeOffset TimestampUtc,
    string Action,           // search_news, open_source, search_tr, describe_tr, run_tr, finish, error
    string Summary,          // 예: "run_tr t1301 · Stock/KOSPI/000660 · 12건 반환"
    string? Detail,          // 요청 파라미터/경고/최종 Selection 요약
    long ElapsedMs);

internal sealed record AiReasoningSessionLog(
    Guid SessionId,
    string Market,           // Stock | OFuture
    string AccountLabel,
    string? Model,
    string? Effort,
    DateTimeOffset StartedAtUtc,
    DateTimeOffset? CompletedAtUtc,
    string Status,           // 진행 중 | 완료 | 실패 | 취소
    int CandidateCount,
    IReadOnlyList<string> Warnings,
    IReadOnlyList<AiReasoningStepLog> Steps,
    string? FinalSummary);   // 예: "총 14종목 평가 · 매수우선 1, 방어 1, 관망 12"
```

---

## 4. 백엔드 파이프라인 연동 설계

### 4.1 로그 저장소 (`SupervisorReasoningLogBuffer` 또는 `MarketSupervisor` 내부)

- 최근 분석 세션(예: 최대 100세션)을 스레드 안전하게 보관하는 인메모리 버퍼를 둡니다.
- `SessionStarted`, `StepAppended`, `SessionCompleted` 시 버전에 해당하는 시퀀스 카운터(또는 `StateChanged` 이벤트)를 증가시켜 UI가 변경 시점에만 갱신하도록 합니다.
- 선택적으로 일자별 JSONL 또는 텍스트 파일(`%LOCALAPPDATA%\DumbTrader\supervisor\reasoning-yyyyMMdd.jsonl`)에 기록해 앱 재시작 후에도 직전 세션을 조회할 수 있습니다.

### 4.2 `CodexSupervisorAnalyst.cs` 계측 포인트

`PlanAsync` 실행 중 다음 지점에서 로그를 기록합니다(콜백 `Action<AiReasoningStepLog>` 또는 `ISupervisorReasoningSink` 인터페이스 주입으로 테스트 용이성 확보):

1. **세션 시작**: 시장(`Stock`/`OFuture`), 계좌 라벨, 사용 모델(`settings.Model`), 추론 강도(`preferences.Effort`), 초기 후보 수(`wanted.Count`), 초기 경고(`OpenDART 키 미설정` 등).
2. **매 라운드 (`round = 0..7`)**:
   - `codex.ExecuteAsync<ToolStep>(...)` 전후 소요 시간 측정 (`Stopwatch`)
   - 반환된 `step.Action`에 따라 요약 문자열 생성:
     - `search_news`: 검색어 `step.Query` 및 추가된 뉴스 건수
     - `open_source`: `step.EvidenceId` 및 본문 로드 결과
     - `search_tr`: 키워드 `step.Query`, 검색 결과 건수
     - `describe_tr`: `step.QueryId` 스키마 조회
     - `run_tr`: `step.QueryId`, `step.InstrumentId`, TR 상태 및 반환 행 수(`result.Rows.Count`)
     - `finish`: `step.Selections` 중 `watch` 외 전략 배정 종목 리스트 + 각 종목 `Reason`
   - 실패/예외/타임아웃 발생 시 `Action = "error"`, 예외 메시지 기록
3. **세션 종료**: 총 소요 시간, 최종 상태(`완료` / `실패` / `취소`), 최종 요약.

### 4.3 `MarketSupervisor.cs` 노출 API

- `internal AiReasoningSessionLog[] GetReasoningLogs()` 메서드를 추가하여 UI가 최신 세션 목록(최신순)을 조회할 수 있게 합니다.
- `ClearReasoningLogs()`를 제공해 사용자가 UI에서 로그 화면을 비울 수 있게 합니다.

---

## 5. UI 설계 (`MarketSupervisorView`)

### 5.1 탭 추가 (`Views/MarketSupervisorView.xaml`)

기존 `<TabControl>`에 4번째 탭으로 `<TabItem Header="AI 추론 로그">`를 추가합니다.

- **상단 툴바**:
  - 계좌/시장 필터 (`전체`, `국내주식`, `해외선물`)
  - `자동 스크롤` 체크박스 (기본 활성)
  - `로그 지우기` 버튼
- **좌측/상단: 분석 세션 목록 (`DataGrid` 또는 `ListView`)**
  - 컬럼: `시각(KST)`, `시장·계좌`, `모델 / 강도`, `상태`, `후보 수`, `소요(초)`, `요약`
- **우측/하단: 선택한 세션의 상세 추론 타임라인**
  - 초기 경고 배지/목록 (`OpenDART 키 미설정` 등)
  - 라운드별 스텝 목록 (`Round`, `Action`, `소요(ms)`, `요약`, `상세 내역`)
  - `finish` 라운드 선택 또는 하단 영역에서 **종목별 최종 판단 (`종목명 · 방향 · 전략 · 판단 사유 · 인용 근거 ID`)**을 깔끔한 읽기 전용 텍스트/리스트로 표시

### 5.2 갱신 방식 (`Views/MarketSupervisorView.xaml.cs`)

- 기존 2초 주기 `DispatcherTimer`의 `Refresh()`에서 `AI 추론 로그` 탭이 활성 상태이거나 로그 버전(시퀀스 번호)이 바뀐 경우에만 목록을 갱신해 불필요한 UI 리렌더링을 방지합니다.
- 사용자가 특정 과거 세션을 클릭해 보고 있을 때는 `SelectedSessionId`를 유지해 자동 갱신으로 선택이 풀리지 않게 합니다.

---

## 6. 예외 처리 및 테스트 계획

1. **테스트 영향 최소화**: `CodexSupervisorAnalyst`의 생성자에서 로그 싱크 파라미터를 선택적(`ISupervisorReasoningSink? reasoningSink = null`)으로 두어 기존 테스트(`SupervisorChecks`)가 수정 없이 통과하도록 유지합니다.
2. **검증 항목**:
   - `MarketRead.Tests.exe`에 `CodexSupervisorAnalyst` 모의 라운드(`search_tr` → `run_tr` → `finish`) 실행 시 `AiReasoningSessionLog`에 라운드별 스텝과 최종 사유가 누락 없이 기록되는지 단위 검증 추가
   - `MarketRead.Tests.exe` 및 `MarketRead.Tests.exe --xing-queries` 전체 통과 확인
   - 실제 앱 실행 후 `AI 운용` → `AI 추론 로그` 탭에서 진행 중/완료 세션 및 라운드 상세가 정상 표시되는지 확인
