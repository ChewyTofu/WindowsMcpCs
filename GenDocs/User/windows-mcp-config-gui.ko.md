<!-- h:080c2c -->
# Windows-MCP Authorization Config GUI

[English](windows-mcp-config-gui.md)

> 이 프로젝트는 100% AI가 만들었습니다.

> 대상: 사용자용 문서입니다.

Windows-MCP `config.toml`의 `[authorization]`, `[server]`, `[tools]`, `[control]`, `[terminal]` 섹션을 편집하는 WinForms 도구입니다.
코드는 이 저장소의 `tools/WindowsMcpConfigGui/`에 있습니다.
서버 본체는 같은 저장소의 `src/WindowsMcpCs/`입니다.
해시 도구 `HashId` 자체의 화면은 GUI에 넣지 않았습니다.
쓰기 명령 인가는 도구 표의 HashId 행이 `FileSystem.write` 규칙을 공유합니다.
읽기 명령은 권한 설정이 필요 없습니다.
`[hash_id]` 섹션은 GUI 편집 대상이 아니며, 저장할 때 알 수 없는 섹션으로 보존됩니다.

Authorization 탭에서는 모드와 도구별 권한을 정합니다.

![config GUI Authorization 탭](../images/config-gui-authorization.png)

Server 탭에서는 transport, host, port, 백그라운드 실행 허용, auth key, 도구 활성화, 화면 조작, 터미널 기본 셸을 정합니다.
auth key는 기본으로 가려져 표시됩니다.

![config GUI Server 탭](../images/config-gui-server.png)

- 대상: `net10.0-windows`, NuGet 패키지 없음.
  다크 테마이며 검증 오류와 상태는 하단 Log에만 표시됩니다.
- **Open**은 파일 대화상자에서 고른 config를 즉시 불러옵니다.
  경로를 입력하고 Enter를 눌러도 존재하면 불러옵니다.
  **New**는 저장 위치와 파일명을 고르게 한 뒤 기본 config를 원자적으로 쓰고 불러옵니다.
  기존 파일을 고르면 교체와 timestamp `.bak` 백업을 먼저 경고합니다.
  이 경우 다른 섹션은 보존되지 않고 새 config로 교체됩니다.
  **Save**도 항상 저장 대화상자를 열어 위치와 파일명을 명시적으로 고르게 합니다.
  취소하면 아무것도 바뀌지 않습니다.
  저장 대화상자는 경로 칸의 폴더와 파일명에서 시작합니다.
  저장할 때는 `[server]`, `[tools]`, `[control]`, `[terminal]`, `[authorization...]`를 함께 씁니다.
  알 수 없는 키와 다른 섹션은 보존합니다.
  기존 파일은 timestamp `.bak`로 백업하고 원자적으로 교체합니다.
  저장하면 경로 칸도 고른 경로로 바뀝니다.
  마지막으로 연/저장한 경로는 `%APPDATA%\WindowsMcpConfigGui\settings.txt`에 기억됩니다.
  Open, New, Save가 모두 기억된 경로를 갱신합니다.
  시작할 때는 기억된 경로가 있으면 불러오고, 없으면 `%USERPROFILE%\.windows-mcp\config.toml`이 있을 때 불러옵니다.
- 모드 목록은 편집·미리보기할 모드를 고릅니다.
  활성 모드는 목록 위 `Active mode: <name>` 텍스트로만 표시됩니다.
  활성 모드나 미리보기 모드를 고르는 별도 선택기는 없습니다.
  불러올 때는 표시와 선택이 모두 config의 `active_mode`에서 옵니다.
  다른 모드를 선택하거나 편집해도 활성 모드는 바뀌지 않습니다.
  활성 모드의 이름을 바꾸면 표시도 따라 바뀌고, 활성 모드를 삭제하면 남은 첫 모드가 활성 모드가 됩니다.
  **Set as active**를 눌러야 Save 때 `active_mode`로 기록됩니다.
  `Default` 모드는 필수이며 이름 변경·삭제할 수 없습니다.
  선택 중에는 이름 변경·삭제 버튼이 비활성화됩니다.
  `Default` 모드가 없는 config를 열면 안전 프리셋이 자동 추가되고 Save는 항상 기록합니다.
  **New**로 만드는 새 config에는 안전 프리셋 `Default`가 포함됩니다.
  이를 `extends`하며 모든 `FileSystem.*` leaf와 명령 실행(터미널)을 `allow`로 추가한 활성 모드 `Development`도 포함됩니다.
  기존 config에 `Development`가 없으면 열 때 자동 추가하고 로그에 남기지만, 기존 활성 모드는 바꾸지 않습니다.
  이미 있는 `Development`와 사용자가 만든 모드, 기존 config에 있던 다른 모드는 보존됩니다.
  보존된 모드는 보통처럼 이름 변경과 삭제가 됩니다.

<!-- h:5453b3 -->
## 권한 모델

모드는 `extends`와 도구별 규칙만 가집니다.
모드 기본 권한과 모드 단위 지연·시간 초과는 없으며, 상속 체인 어디에도 규칙이 없으면 **거부**됩니다.
도구 규칙은 `allow`, `ask`, `deny` 중 하나이고, GUI 도구만 `allow+control`, `ask+control`도 쓸 수 있습니다.
도구별로 `delay_seconds`, `approval_timeout_seconds`(`0`은 무기한), `on_timeout`(`deny` 또는 `allow`)을 지정할 수 있습니다.
빈칸/inherit 값은 TOML에 쓰지 않습니다.
덮어쓰기가 없는 규칙은 문자열로, 있는 규칙은 인라인 테이블로 기록됩니다.

```toml
[authorization]
active_mode = "work"

[authorization.modes.Default.tools]
Click = "allow+control"
PowerShell = { action = "ask", delay_seconds = 1.25, approval_timeout_seconds = 12.5, on_timeout = "allow" }
"FileSystem.delete" = "deny"

[authorization.modes.work]
extends = "Default"
```

`+control`은 화면 조작권까지 잡는다는 뜻입니다.
에이전트는 바깥 호출이 끝날 때까지 실제 데스크톱을 잡고, 끝나면 바로 놓습니다.
`Click`, `Type`, `Scroll`, `Move`, `Shortcut`, `MultiSelect`, `MultiEdit`, `App.resize`, `App.switch`에만 제공됩니다.
모드 있는 도구는 `Tool.mode` leaf 규칙만 있으며 `App`, `FileSystem` 같은 상위 행은 없습니다.
`ControlStatus`는 항상 허용되고 설정할 수 없습니다.
표에서는 `Observation` 그룹의 읽기 전용 행으로 표시됩니다.
`Batch`도 항상 허용되어 권한 행이 없습니다.
둘 다 끄려면 Server 탭 도구 체크박스로 `[tools] exclude`에 넣습니다.

도구 표는 다음 그룹으로 나뉩니다.
**GUI control — App**(`App.resize`, `App.switch`만), **GUI control**, **App launch**(`App.launch`, `App.launch_executable`), **Observation**, **Files**, **Binary files**, **Command execution**, **System — Terminal session**, **System — Process**, **System — Registry**, **System — Clipboard**, **System — Other**입니다.
명령 실행은 **Command execution** 그룹의 `Terminal.open`, `Terminal.run`, `PowerShell` 명시 leaf 행입니다.
서버에서는 명시 `Terminal.open`/`Terminal.run` 규칙이 우선하고, 없으면 `PowerShell` 규칙을 따릅니다.
열은 Tool, Permission, Delay, Timeout, On timeout, Final, Rule source입니다.
`extends`는 Modes 패널에서 편집합니다.
Delay와 Timeout은 숫자와 소수점 하나만 입력할 수 있고 빈칸은 inherit입니다.
붙여넣은 텍스트에도 같은 제한이 적용되며, 부호와 지수 표기는 거부됩니다.
빈칸에는 상속값이 흐리게 표시되며, 상속값이 없을 때만 기본값 `0`과 `20`이 표시됩니다.
흐린 표시는 표시 전용이라 편집은 빈칸에서 시작하고, 빈칸은 TOML에 쓰이지 않습니다.
숫자 셀은 Enter나 셀을 떠날 때 확정되고 Escape로 취소됩니다.
표를 새로 고쳐도 스크롤 위치와 선택한 셀은 유지됩니다.
상속된 **On timeout** 값은 Rule source 열에 표시됩니다.
**Binary files**의 `Files download`와 `Files upload`는 각각 `FileSystem.read`와 `FileSystem.write` 규칙의 alias입니다.
바이너리 `/files` 엔드포인트가 그 규칙을 씁니다.
어느 행을 편집해도 같은 규칙이 바뀝니다.
별도 TOML 키를 만들지 않습니다.

**Set as default**는 확인 후 현재 선택한 모드의 규칙과 `extends` 설정을 안전한 기본 프리셋 값으로 교체합니다.
모드 이름은 유지합니다.
활성 모드는 바꾸지 않으며, 선택한 모드를 활성화하려면 **Set as active**를 씁니다.
GUI 조작 도구는 `allow+control`이고, 앱 실행 모드(`App.launch`, `App.launch_executable`)는 화면 조작이 아니므로 **App launch** 그룹에 따로 있고 일반 `allow`입니다.
`+control`을 붙일 수 없습니다.
관찰, 읽기 전용 파일 작업, `Process.list`, `Clipboard.get`, `Notification`은 `allow`입니다.
`Terminal.result`, `Terminal.list`도 `allow`입니다.
파일 변경과 `Terminal.open`, `Terminal.run`, `PowerShell`, `Process.kill`, `Clipboard.set`, `Terminal.close`는 `ask`입니다.
Development 모드는 `Terminal.open`, `Terminal.run`, `PowerShell`을 명시적으로 `allow`합니다.
`Registry`는 전부 `deny`입니다.

최종값은 같은 leaf 규칙을 `extends` 체인에서 자식 모드부터 찾습니다.
자식 모드에 규칙이 없으면 부모 모드의 같은 `Tool.mode`를 상속합니다.
구형 상위 규칙(`FileSystem = "allow"` 등)은 로드할 때 leaf 규칙으로 변환되며 저장할 때는 leaf만 기록됩니다.
구형 `Terminal.start`/`send`/`read`/`wait`/`status` 규칙은 각각 `Terminal.open`/`run`/`result`/`result`/`list`로 마이그레이션됩니다.
명시적인 현재 규칙이 이미 있으면 그 규칙이 우선하고 구형 규칙은 제거됩니다.
권한, 지연, 승인 시간, 시간 초과 처리는 각각 독립적으로 해석되며 기본값은 deny / 0 / 20 / deny입니다.

`[authorization]` 섹션이 있으면 권한 검사가 켜집니다.
`enabled` 키는 없습니다.
구형 설정은 로드할 때 경고와 함께 변환됩니다.
구형 `enabled`, `desktop_policy`, 모드 기본값과 모드 단위 지연·승인 시간·시간 초과 처리는 제거됩니다.
비GUI 도구의 `+control`은 일반 권한으로 바뀝니다.
구형 상위 도구 규칙은 leaf 규칙으로 변환됩니다.
`ControlStatus`와 `Batch` 규칙은 제거됩니다.
서버가 두 규칙을 모두 거부하기 때문입니다.

이 편집기는 ACL을 바꾸지 않습니다.

<!-- h:8f03ae -->
## 빌드

```cmd
dotnet build -c Release
```

<!-- h:9c9f2f -->
## 셀프테스트

샘플 config를 생성해 검사합니다.
그룹 모델, 구형 설정 변환, 숫자 입력 제한, 필수 Default, 마지막 경로 기억을 검사합니다.
Default 프리셋, 명령 실행 명시 leaf 행과 구형 Terminal 규칙 마이그레이션, 도구별 소수 타이밍, 상속, 규칙 없음=deny를 검사합니다.
서버 설정과 더미 auth key 왕복, `[terminal] default_shell` 왕복, 알 수 없는 키·섹션 보존을 검사합니다.
원자적 저장과 TOML 왕복도 검사합니다.

```cmd
dotnet run -c Release -- --self-test
```

<!-- h:1aa10b -->
## 서버 설정

**Server** 탭에서 `[server]` transport(`stdio` / `sse` / `streamable-http`), host, port, auth key를 편집합니다.
Background run(`[server] allow_background`)은 기본값이 꺼짐(`false`)입니다.
꺼져 있으면 사용자에게 보이는 콘솔 창 없이 숨김·분리 실행된 서버는 시작을 거부합니다.
백그라운드로 돌리려면 여기서 켜서 저장한 뒤 서버를 다시 시작하십시오.
`[tools]` 도구별 활성화 체크박스와 `[control]` 활성화, idle timeout도 편집합니다.
체크하면 활성화입니다.
`[terminal] default_shell`(`cmd` 또는 `powershell`)도 여기서 정합니다.
`Terminal` 세션을 열 때 셸을 지정하지 않으면 이 값을 쓰며, 다음 세션부터 재시작 없이 적용됩니다.
체크를 풀면 `[tools] exclude`에 기록되어 `tools/list`에서 빠집니다.
config에 있던 알 수 없는 제외 이름은 그대로 보존됩니다.
구형 `control.policy`(`relaxed` / `balanced` / `strict`)는 지원하지 않으며, 로드할 때 경고하고 저장할 때 제거합니다.
대신 인가 모드가 도구별 권한을 정합니다.
이 섹션들의 알 수 없는 키(예: `language`, `allow_insecure_remote`, `consent_countdown_seconds`)와 `[security]` 같은 다른 섹션은 보존합니다.
transport, host, port, 기본 셸 값은 검증됩니다.

auth key는 정확히 불러오고 기본 마스킹되며 **Show**로 볼 수 있습니다.
Log에는 기록되지 않고, 수정하지 않으면 그대로 저장됩니다.
비우면 `auth_key`가 제거됩니다.
transport, host, port, Background run과 도구 활성화 변경은 서버 재시작 후 적용됩니다.
Terminal 기본 셸 변경은 재시작 없이 다음 세션부터 적용됩니다.
New config는 `streamable-http`, host `0.0.0.0`, 포트 8000, Background run 꺼짐으로 시작합니다.
auth key는 없습니다.
`Registry`와 `Process`는 제외됩니다.
control은 활성화되고 idle timeout은 0.1초입니다.
`[terminal] default_shell`은 `cmd`입니다.
host 입력칸에는 따옴표를 넣지 마세요.
GUI는 auth key를 발급하지 않습니다.
발급은 `windows-mcp-cs auth`, 재발급은 `windows-mcp-cs auth --force`로 합니다.
키를 바꾸면 에이전트 쪽 연결 키도 보안 입력으로 다시 맞춰야 합니다.

창은 작업 영역에 맞춰 열리고 최소 크기는 1024x640입니다.
경로 행, 고정 크기 탭, 모드·설정 패널, 표, 도구 체크박스와 Log는 창 크기에 따라 조정됩니다.
Server 탭은 공간이 부족하면 스크롤됩니다.
