# DumbTrader.TrLimits

Windows에서 XingAPI COM과 .NET 9 Desktop Runtime(x86)을 사용한다. Visual Studio에서 솔루션을 빌드하거나 Developer PowerShell의 저장소 루트에서 다음 명령을 실행한다.

~~~powershell
MSBuild.exe .\DumbTrader.TrLimits\DumbTrader.TrLimits.csproj /restore /p:Configuration=Debug
$cli = '.\DumbTrader.TrLimits\bin\Debug\net9.0-windows\DumbTrader.TrLimits.exe'
& $cli --demo
~~~

인수 없이 실행해도 모의투자에 접속한다. CLI는 별도 세션에 로그인하며 ID와 비밀번호를 콘솔에서 입력받는다. 실서버는 인증서 비밀번호도 입력한다. 실행 중인 DumbTrader의 세션이나 저장된 비밀번호를 사용하지 않는다.

~~~powershell
& $cli --live .\live-limits.csv
& $cli --offline .\inventory.csv
~~~

출력 경로를 생략하면 현재 디렉터리에 서버와 실행 시각이 포함된 CSV를 만든다. 기존 파일은 보존한다. 오프라인 모드에서는 로그인 없이 목록만 기록한다.

빌드에 포함된 Res의 Func 코드를 한 번씩 검사한다. 실시간 Feed는 제외한다. 로그인 성공 후 XAQuery의 네 가지 카운터만 읽으며 Request는 호출하지 않는다. CSV는 UTF-8 BOM 형식이다.

| 열 | 의미 |
|---|---|
| Server, CheckedAt | 실행 모드와 로컬 시각(UTC 오프셋 포함) |
| TR, Title | 코드와 리소스 명칭 |
| PerSec, BaseSec | BaseSec초 동안 허용된 건수와 기준 시간 |
| Limit, Requests | 해당 TR의 10분 한도와 최근 10분 요청 수 |
| Status, Error | 판정과 연결 상태 또는 COM 오류 코드 |

단기 값이 모두 양수일 때 Limit 0은 해당 TR의 10분 제한 없음으로 해석한다. 음수 Requests는 사용량 미확인이다. 미확인 값은 원본 그대로 남기며 읽지 못한 값은 비운다. 이 결과만으로 별도 공통 제한 유무를 판단할 수 없다.

종료 코드 0은 완료, 1은 실행 실패, 2는 CSV 저장 후에도 한도 미확인 TR이 남았음을 의미한다.
