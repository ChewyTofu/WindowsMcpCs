# WindowsMcpCs

[English](README.md)

> 이 프로젝트는 100% AI가 만들었습니다.

> 대상: 사용자용 문서입니다.

Python Windows-MCP 포크를 C#으로 교체한 MCP 서버입니다.
기존 `~/.windows-mcp/config.toml`을 그대로 읽으므로 전송 방식, 호스트, 포트, 인증 키, 도구 제외, 인가 모드가 유지됩니다.
연결 과정은 [local-connection-log.ko.md](https://github.com/ChewyTofu/muse-local-setup-log/blob/main/GenDocs/local-connection-log.ko.md)를 참고하세요.
이 문서는 그 과정을 반복하지 않습니다.
도구별 인자와 호출 방법은 이 문서에 복사하지 않습니다.
그 원본은 서버가 `tools/list`로 주는 도구 설명과 `inputSchema`입니다.

## 전체 그림

Muse는 자체 VM에서 실행되며, Tailscale을 거쳐 이 PC의 WindowsMcpCs 서버에 도구 호출을 보냅니다.
서버는 제한 Windows 계정 `muse`로 실행되므로, 파일과 명령은 그 계정이 접근할 수 있는 범위 안에서만 동작합니다.
호출이 실제로 실행되기 전에는 서버 안의 인가 계층이 모드별 규칙으로 허용, 승인 요청, 거부를 정합니다.
화면 조작 도구는 여기에 더해 화면 조작권 검사를 거칩니다.

```mermaid
flowchart LR
    Muse["Muse 에이전트<br/>(자체 VM)"] -->|"Tailscale"| Auth
    subgraph Win["WindowsMcpCs 서버 (제한 계정 muse)"]
        Auth["인가 계층<br/>모드별 allow·ask·deny"] --> Tools["도구 실행"]
    end
    Tools --> Desk["데스크톱<br/>화면 확인·조작"]
    Tools --> Cmd["명령<br/>PowerShell·Terminal·Batch"]
    Tools --> Files["파일<br/>FileSystem·/files 전송"]
    GUI["config GUI"] -->|"모드·권한 저장"| Auth
    User["사용자"] -->|"ask 승인·화면 되찾기"| Auth
```

| 구분      | 한눈 요약                                                 |
|-----------|-----------------------------------------------------------|
| 실행 위치 | 서버는 Windows PC에서 제한 계정 `muse`로 실행됩니다.      |
| 연결      | Muse VM에서 Tailscale을 거쳐 도구 호출을 보냅니다.        |
| 안전 경계 | 폴더 ACL이 바깥 경계이고, 인가 계층이 그 안쪽 경계입니다. |
| 권한      | 도구와 모드마다 `allow`, `ask`, `deny`를 정합니다.        |
| 화면 조작 | `+control` 규칙은 화면 조작권까지 요구합니다.             |
| 파일 전송 | `/files`가 바이트를 그대로 스트리밍합니다.                |
| 묶음 실행 | `Batch`와 `Terminal`이 여러 호출과 세션을 묶습니다.       |
| 설정      | config GUI에서 모드와 권한을 정해 저장합니다.             |

## 실행

```cmd
dotnet build WindowsMcpCs.slnx -c Release
src\WindowsMcpCs\bin\Release\net10.0-windows\windows-mcp-cs.exe serve
```

- `serve [--config <경로>] [--port <n>] [--host <h>]`: MCP 서버 실행.
  기본값은 config 파일에서 가져옵니다. 전송 방식은 config/CLI대로
  `stdio`, `sse`, `streamable-http`를 지원하고, TLS·stateless·OAuth·
  IP 허용 목록·CORS·TrustedHost 설정도 Python 포크와 같은 의미입니다.
  비루프백 주소에 인증 없이 바인딩하면 시작을 거부합니다
  (`--allow-insecure-remote`로만 허용).
  백그라운드 실행(사용자에게 보이는 콘솔 창 없이 숨김·분리 실행)은
  기본값 `false`라 시작을 거부합니다. 허용하려면 config GUI Server
  탭의 Background run을 켜거나 config `[server]`에
  `allow_background = true`를 적으십시오. CLI·환경변수 우회는
  없습니다. `install`(로그인 시 백그라운드 시작 등록)도 같은 허용이
  필요합니다.
- `auth [--force]`: Python 포크와 같은 방식으로 인증 키를 발급하고
  키와 클라이언트 설정 JSON을 출력합니다. config의 서버 설정을
  다시 쓰므로 실행 전에 확인하십시오.
- `install`/`uninstall`: Python 포크와 같은 클라이언트 등록 명령입니다.

HTTP 엔드포인트는 `/mcp`(Streamable HTTP/SSE JSON-RPC)와
바이너리 전송 `/files`, `/files/batch/upload`, `/files/batch/download`이며,
기존 VM 클라이언트와 와이어 호환입니다. `/files`도 파일마다
`FileSystem.read`/`FileSystem.write` 인가를 거칩니다.

## 왜 바꿨는지

기존 구조는 도구를 켜고 끄는 수준이었습니다.
같은 도구 안에서도 읽기처럼 안전한 호출과 삭제·명령 실행처럼 위험한 호출을 나눌 수 없었습니다.
화면 조작 동의도 호출별 승인과는 다른 문제였고, `relaxed`/`balanced`/`strict` 정책은 그 둘을 한 단계로 뭉뚱그렸습니다.
설정을 텍스트로 직접 고치는 방식 역시 모드와 상속이 늘어나면 실수하기 쉬웠습니다.
큰 바이너리 파일은 MCP JSON에 실어 보내기 부적합했습니다.

그래서 Python 포크는 다음을 바꿨고, 이 C# 교체본은 그 동작을 그대로 이어받았습니다.

- **호출별 권한**: 도구와 도구 모드마다 `allow`, `allow+control`, `ask`, `ask+control`, `deny`를 정합니다.
  `+control`은 GUI 조작 도구에만 쓰며, 파란 표시와 사용자 되찾기를 포함한 화면 조작권까지 요구합니다.
- **모드와 상속**: 상황별 모드를 만들고 `extends`로 상속합니다.
  모드 있는 도구는 `도구.모드` leaf 규칙만 쓰며, 상속 체인 어디에도 규칙이 없으면 거부됩니다.
  `Default` 모드는 반드시 존재하며 삭제할 수 없습니다.
  새 config에는 안전 프리셋 `Default`와, 이를 상속해 모든 `FileSystem.*` leaf와 명령 실행을 `allow`로 추가한 활성 모드 `Development`가 들어 있습니다.
  config 모델의 자세한 판단은 [config GUI 문서](GenDocs/windows-mcp-config-gui.ko.md)에 있습니다.
- **도구별 타이밍과 승인 창**: 지연, 승인 대기 시간, 시간 초과 시 처리를 도구마다 정합니다.
  기본값은 지연 0초, 승인 시간 20초, 시간 초과 시 거부입니다.
  `ask`는 도구, 모드, 적용 규칙, 인자 요약을 보여주며, Allow를 눌러야 실행되고 창을 닫으면 거부됩니다.
- **바이너리 파일 전송**: 같은 서버의 `/files`가 파일 바이트를 그대로 스트리밍합니다.
  별도 정책이 아니라 `FileSystem.read`와 `FileSystem.write` 권한을 그대로 따릅니다.
  기존 파일 교체와 해시 검증은 명시할 때만 하며, 여러 파일 묶음 전송도 파일마다 권한 검사를 거치고 전부 검증된 뒤에야 목적 파일을 교체합니다.
  이 엔드포인트는 MCP 도구가 아니라 `tools/list`에 설명이 없으므로 호출 형식을 여기에 남깁니다.
  단일 파일은 `GET /files?path=...` 다운로드와 `PUT /files?path=...` 업로드이며, 교체는 `overwrite=true`, 해시 검증은 `x-sha256` 헤더로 명시합니다.
  여러 파일(1~200개)은 `POST /files/batch/download`와 `POST /files/batch/upload`로 보내며, 본문은 경로·크기·SHA-256을 담은 JSON manifest 한 줄 뒤에 파일 바이트가 순서대로 이어지는 형식입니다.
  다운로드 요청 본문은 `{"paths": [...]}` JSON이고, 업로드 manifest의 경로는 중복될 수 없습니다.
- **묶음 실행 `Batch`**: 여러 도구 호출을 한 요청으로 순서대로 실행하고 결과 묶음을 한 번에 반환합니다.
  각 하위 호출은 따로 보낸 것과 똑같이 권한, 지연, 화면 조작권 검사를 거칩니다.
  `Batch` 자체는 항상 허용되며 규칙을 정할 수 없고, 끄려면 `[tools] exclude`에 넣습니다.
  텍스트 결과에는 기본 크기 제한이 없으며, 제한은 호출자가 인자로 정할 때만 적용됩니다.
- **지속 터미널 세션 `Terminal`**: cmd/PowerShell 프로세스를 서버 안에 계속 살려 두어 `cd`와 환경변수, 오래 실행되는 프로그램이 다음 호출까지 유지됩니다.
  셸을 지정하지 않으면 config의 `[terminal] default_shell` 값(기본값 `cmd`)을 쓰며, 설정 GUI의 Server 탭에서 바꾸면 다음 세션부터 재시작 없이 적용됩니다.
  `visible=true`로 여는 cmd 창은 `window_mode`로 고릅니다.
  `mirror`(기본값)는 한 방향 표시 창이고, `interactive`는 셸 자체의 실제 콘솔 창(cmd.exe/PowerShell UI)을 열어 사람이 같은 셸에 명령을 칠 수 있으며 에이전트 명령도 그 창에서 실행돼 출력·에러가 창과 세션 버퍼 양쪽에 뜹니다.
  interactive 창을 닫으면 셸이 끝나고, mirror 창을 닫으면 보기만 멈춥니다.
  명령 실행은 하나의 권한이라 `Terminal.start`와 `Terminal.send`는 별도 규칙 없이 `PowerShell` 규칙을 따릅니다.
  둘 다 같은 명령을 같은 계정으로 실행하므로, 구분하면 한쪽 deny를 다른 쪽으로 우회할 수 있기 때문입니다.
- **가려진 창 캡처 `Screenshot`**: 지정한 창만 다른 창에 가려져 있어도 캡처합니다.
  최소화된 창은 명시 없이는 조용히 복원하지 않으며, 권한은 기존 `Screenshot` 규칙을 따릅니다.
- **화면 조작권 자동 해제**: 바깥 호출이 끝나는 즉시 조작권이 사라집니다.
  `Batch` 안에서는 단계 사이에 풀리지 않고 `Batch` 호출이 끝날 때 해제됩니다.
  사용자가 되찾는 방법은 `Ctrl+Alt+Shift+Backspace`뿐이며, 마우스 이동으로는 풀리지 않습니다.
  GUI 도구 내부의 고정 sleep도 없앴습니다.
  클릭 뒤 화면을 다시 보고 판단하므로 고정 대기가 중복이기 때문입니다.
  2026-12-17 라이브 확인에서 새 도구 설명 반영, `Batch` 동작, 바깥 호출 종료 즉시 해제를 확인했습니다.
  같은 날 `Terminal` visible 창도 라이브로 확인했습니다.
  `mirror`는 cmd 창으로 명령·출력·에러를 한 방향으로 보여 주고, `interactive`는 실제 cmd.exe 창을 열어 사람이 직접 칠 수 있으며 에이전트 명령과 에러도 그 창과 세션 버퍼 양쪽에 떴습니다.
  세션에서 `whoami`를 실행해 제한 계정 `muse`로 도는 것을 확인했습니다.
  시작 폴더가 `C:\Windows\System32`여도 그 계정은 읽기·실행만 가능해 파일 생성 시도가 거부됐고, 기존 시스템 파일 수정·삭제 권한도 없었습니다.
- **콘솔 로그**: 도구 호출, Batch 단계, Terminal 세션, 파일 전송을 서버 콘솔에 남깁니다.
  비밀값은 가려집니다.

## 도구

기존 도구 전부(ControlStatus, Batch, App, DisplayInventory, PowerShell,
FileSystem, Snapshot, Screenshot, Click, Type, Scroll, Move, Shortcut,
Wait, WaitFor, Scrape, MultiSelect, MultiEdit, Clipboard, Notification,
Terminal, Process, Registry)에 해시 도구 `HashId`가 모듈(`src/HashId`)로
추가됐습니다. Process/Registry는 현재 config에서 제외돼 있어 목록에
나오지 않으며, 제외를 풀면 동작합니다.
GUI에는 해시 도구를 넣지 않았습니다.

도구 의미·기본값·반환 문구·오류 코드는 Python 포크 원본을 그대로
따릅니다. 예를 들어 Terminal의 `name`이 곧 `session_id`이고, WaitFor
조건은 문서화된 다섯 개(text_exists, active_window, element_exists,
element_enabled, focused_element)만 받으며, Click/Type의 `label`은
마지막 Snapshot이 부여한 정수 id이고, Snapshot/Screenshot의 `region`은
`[left, top, right, bottom]`, `display`는 인덱스 배열입니다. Batch의
`expect`·절단·timeout 종료 보고, FileSystem의 줄 단위 읽기·Desktop
기준 상대 경로, Scrape의 SSRF 차단과 untrusted 울타리도 원본대로입니다.

해시 도구의 등록 파일 위치는 config의 `[hash_id] registry_root` 또는
호출 인자 `registry_root`로 지정합니다. 읽기 명령
(check/get/expand/new-id)은 권한 설정이 필요 없고, 쓰기 명령은
`HashId.<명령>` 인가 규칙을 따릅니다.

## 인가

Python 포크와 같은 모양입니다. 잎 키(예: `FileSystem.write`),
`allow`/`allow+control`/`ask`/`ask+control`/`deny`, 규칙 없음은 거부,
부모 규칙은 잎으로 확장되고, 규칙별 `delay_seconds`/
`approval_timeout_seconds`/`on_timeout`를 지원합니다.
`Terminal.start/send`는 `PowerShell` 규칙이 있을 때 그 규칙을 따르고,
Batch 단계마다 인가가 적용됩니다. `ask` 승인 창이 열려 있는 동안에는
ControlStatus 외 호출이 거부되고, 승인 창은 마스킹된 인자를 보여주며
Enter로 승인되지 않습니다. 인가 설정은 호출마다 다시 읽고, 파일이
사라지거나 깨지면 닫힌 쪽으로 실패합니다.

데스크톱 제어 소유권도 원본대로입니다: 상태 기계
(disabled/unavailable/user/ready/ai/takeover_pending), 동의 카운트다운
(기본 10초), 물리 입력 억제와 Ctrl+Alt+Shift+Backspace 회수, 입력
원장, 오버레이 표시, Batch 동안 소유권 유지, `[control]` 설정
(enabled/idle_timeout_seconds/consent_countdown_seconds).

## GUI로 설정 파일을 생성합니다

설정의 기준은 이 저장소 `tools/WindowsMcpConfigGui`의 C# GUI입니다.
GUI에서 모드와 도구별 권한을 정하고 저장하면 서버가 그 config를 읽어 동작합니다.
권한 변경은 다음 호출 전에 다시 읽으므로 서버 재시작이 필요 없습니다.
Server 탭 변경은 서버 시작 때 읽으므로 재시작이 필요합니다.
단, `[terminal] default_shell` 변경은 재시작 없이 다음 `Terminal` 세션부터 적용됩니다.
자세한 사용법은 [Windows-MCP Authorization Config GUI](GenDocs/windows-mcp-config-gui.ko.md)를 참고하세요.

아래는 실제 config를 연 Authorization 탭입니다.
왼쪽에서 모드를 고르고, 오른쪽 표에서 도구별 권한과 최종값을 확인합니다.

![config GUI Authorization 탭](GenDocs/images/config-gui-authorization.png)

## 알려진 차이 (Python 포크 대비)

- config GUI는 이 솔루션의 `tools/WindowsMcpConfigGui`에 있습니다.
  config 파일 형식이 같아서 Python 포크와도 그대로 동작합니다.
- 오버레이/캡처 플래시의 렌더링은 원본보다 단순합니다. 상태·동의·
  억제·회수 같은 행동 의미는 원본대로입니다.
- Firefox IA2 DOM 폴백은 재현하지 않았습니다. Chromium 계열 DOM과
  UIA 트리는 제공합니다.
- 퍼지 매칭(App 실행/전환, Process 목록)은 원본 라이브러리와 점수가
  완전히 같지 않을 수 있는 근사 구현입니다.
- `HashId` 도구는 Python 포크에 없는 의도적 추가입니다.

## 문서 목록

- 사용자용: [Windows-MCP Authorization Config GUI](GenDocs/windows-mcp-config-gui.ko.md): config GUI 사용법입니다.
- 에이전트용: [포팅 검증](GenDocs/port-verification.ko.md): Python 원본 반영과 구조 변경 뒤의 검증 절차입니다.
- 에이전트용: [검증 체크리스트](GenDocs/verification-checklist.ko.md): 이 저장소 고유의 커밋 전 확인 항목입니다.
- 에이전트용: [upstream 반영 기록](GenDocs/upstream-log.ko.md): upstream 커밋의 반영 여부와 이유입니다.
- 에이전트용: [문제 해결](GenDocs/troubleshooting/windows-mcp.ko.md): 확인된 문제의 원인과 우회 방법입니다.
- 에이전트용: [AGENTS.ko.md](AGENTS.ko.md): 에이전트용 규칙과 이 저장소의 구조·경계입니다.

## 테스트

```cmd
dotnet run --project tests\WindowsMcpCs.Tests -c Release
```
