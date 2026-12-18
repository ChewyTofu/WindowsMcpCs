<!-- h:8ace0b -->
# 문제 해결

[English](windows-mcp.md)

> 이 프로젝트는 100% AI가 만들었습니다.

> 대상: 에이전트용 문서입니다.

확인된 문제의 원인과 우회 방법만 적습니다.
검증 절차는 [포팅 검증](../port-verification.ko.md)에 있습니다.

<!-- h:e63662 -->
## 창 캡처

같은 제목의 창이 여러 개이면 제목만으로 캡처 대상을 정하지 않습니다.
`Screenshot`의 `window_hwnd`와 `pid`를 함께 지정합니다.
최소화된 창은 `restore_minimized`를 명시하지 않으면 조용히 복원하지 않고 오류를 냅니다.

2026-12-18에 고쳐진 문제: `Screenshot`에 `pid`를 정수로 줘도 `pid must be an integer` 오류가 났고, `window_hwnd`를 정수로 줘도 같은 오류가 났습니다.
원인은 C# `int`로 만들어진 JSON 값이 `long` 변환에 답하지 않는 것이었고, `window_hwnd`가 Int32 범위를 넘으면 검증 단계에서도 거부됐습니다.
지금은 `window_hwnd`를 `IntPtr`로, `pid`를 `int`로 읽고, Int32 범위를 넘는 핸들도 받습니다.
서버를 재시작하기 전에는 실행 중인 서버에 이 수정이 적용되지 않습니다.

<!-- h:3a08eb -->
## 서버가 시작되지 않음

config에 설정된 포트가 이미 사용 중이면 `Failed to bind to address http://[::]:<설정된 포트>: address already in use` 형태의 오류로 시작이 거부됩니다.
기본 포트를 그대로 쓰는 경우 `<설정된 포트>`는 8000입니다.
같은 포트로 서버 두 개를 띄울 수는 없습니다.
기존 서버를 멈춘 뒤 다시 켭니다.

보이는 콘솔 창 없이 숨김·분리 실행하면 백그라운드 실행 거부 오류로 시작이 거부됩니다.
기본값이 `allow_background = false`이기 때문입니다.
백그라운드로 돌리려면 config GUI Server 탭에서 Background run을 켜서 저장한 뒤 다시 시작합니다.

<!-- h:ebe9ce -->
## 서버 재시작과 Release 빌드 복사 실패

서버가 실행 중이면 `windows-mcp-cs.exe`와 `HashId.dll` 등이 잠겨 Release 빌드가 복사 단계(MSB3026, MSB3027)에서 실패합니다.
컴파일 오류가 아닙니다.
서버 교체와 재시작은 사용자가 합니다.
에이전트는 재시작이 필요하다는 사실과 근거를 보고하고 임의로 재시작하지 않습니다.

재시작 순서는 다음과 같습니다.

1. 서버가 돌고 있는 보이는 콘솔 창에서 Ctrl+C를 눌러 서버를 멈춥니다.
2. 저장소 루트에서 Release 빌드합니다.

   ```cmd
   dotnet build WindowsMcpCs.slnx -c Release
   ```

3. 보이는 터미널에서 서버를 다시 켭니다.
   Release 출력 폴더가 `muse` 계정 `Path`에 등록돼 있으면 짧은 명령을 씁니다.

   ```cmd
   windows-mcp-cs serve
   ```

   등록돼 있지 않으면 저장소 루트 기준 상대 경로로 실행합니다.

   ```cmd
   src\WindowsMcpCs\bin\Release\net10.0-windows\windows-mcp-cs.exe serve
   ```

4. 에이전트가 연결과 도구 호출로 새 빌드가 도는지 확인합니다.

<!-- h:2b0bbb -->
## 터미널 창 포커스와 명령 오염

2026-12-18에 확인된 문제: interactive 세션을 열면 새 콘솔 창이 사용자 키보드 포커스를 빼앗았고, 그 순간 친 키가 첫 명령 앞에 붙어 `lecho`, `34543echo`처럼 오염됐습니다(10회 중 1회 재현).
원인은 interactive 명령이 실제 콘솔 입력 큐에 키 이벤트로 주입돼 물리 키보드와 같은 큐를 공유하기 때문입니다.
지금은 interactive와 mirror 창 모두 활성화 없이 열려 포커스를 빼앗지 않습니다.
또 매 `send` 주입 전에 입력 큐를 비우고 현재 프롬프트 줄을 지워 오염을 막습니다.
단점: 사용자가 쳐 두었지만 아직 제출하지 않은 입력은 에이전트 명령 전에 삭제됩니다.
서버를 재시작하기 전에는 실행 중인 서버에 이 수정이 적용되지 않습니다.

<!-- h:2a33d4 -->
## interactive 세션의 helper가 죽어 send가 실패함

2026-12-18에 확인된 문제: interactive 세션 `client-build`가 목록에서 `alive=true`로 보였지만 `send`는 interactive console helper가 종료됐다는 오류(exit code 2)로 실패했습니다.
interactive 세션은 셸 프로세스와, 그 콘솔에 붙어 키 입력을 주입하는 helper 프로세스 두 개로 이뤄집니다.
helper만 죽으면 셸 창은 남아 있어도 에이전트 명령이 닿지 않습니다.
원인은 상태 보고가 셸 생존만 `alive`로 보고하고 helper 상태를 보고하지 않은 것이었습니다.
지금은 helper가 죽은 interactive 세션을 `alive=false`, `helper_alive=false`, `helper_exit_code`로 보고하고, `send`와 같은 이름의 중복 `start` 오류도 복구 방법을 안내합니다.
복구 절차는 그 세션을 `close`로 닫고 같은 이름으로 다시 `start`하는 것입니다.
셸 상태(cwd, 환경변수)는 새 세션으로 이어지지 않으므로 필요한 폴더와 환경은 다시 설정합니다.
서버를 재시작하기 전에는 실행 중인 서버에 이 수정이 적용되지 않으며, 재시작 전에는 `send` 오류 문구로 판별해 같은 복구 절차를 씁니다.
