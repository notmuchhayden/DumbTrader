# DumbTrader
* WPF 주식 자동매매 프로그램 프로젝트

## AI 운용 모니터링

탐색에서 **AI 운용 모니터링**을 열면 국내주식과 해외선물의 최근 판단을 함께 볼 수 있습니다. 분석 시작·중지와 자동 매매 설정은 **AI 운용**에서 관리합니다.

- 상세 보기에서 종목 또는 월물, 계좌 별칭과 봉 주기를 고릅니다. 비교 월물은 수익률 비교, 월물 간 가격차, 이동 상관을 선택했을 때만 추가로 구독합니다.
- 차트의 AI 핀이나 최근 변화의 발표 행을 누르면 당시 자료가 열립니다. 근거 버튼은 해당 시점의 패널을 강조합니다. **실시간 복귀**를 누르면 이전 선택으로 돌아갑니다.
- 가격과 거래량, VWAP, CVD는 실제 수집 구간을 기준으로 표시합니다. 월물 간 가격차는 두 호가의 관측 시각과 계약 규격이 확인될 때만 계산합니다. 장전·동시호가 예상값은 별도로 조회합니다.
- 5분·30분 이력 검증은 같은 계좌 별칭과 종목·월물에 저장된 발표 자료를 사용합니다. 재생 점수는 모의 운용 성과나 실현 수익률과 구분합니다. 예측 확률과 예상 범위는 후속 검증 전까지 표시하지 않습니다.

발표 이력과 압축된 시세 자료는 기존 `%LOCALAPPDATA%\DumbTrader\supervisor\supervisor.db`의 `MonitoringDecisions`에 보관합니다. 설치 전 과거 판단의 발표 시각을 소급해서 만들지 않습니다. 추가 TR은 세 보기 합산 10분에 최대 30건이며 연속 페이지도 포함합니다.

Windows에서 Xing COM과 Visual Studio MSBuild가 준비된 경우 다음 명령으로 모의 시세, 판단 저장, 시장 조회, 이력 검증과 WPF 화면을 검사할 수 있습니다. 증권사 로그인은 필요하지 않습니다.

```powershell
MSBuild.exe tests\Mcp\MarketRead.Tests.csproj /t:Build /p:Configuration=Debug /m
.\tests\Mcp\bin\Debug\net9.0-windows\MarketRead.Tests.exe --monitoring
```
