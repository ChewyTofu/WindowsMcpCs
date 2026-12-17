# WindowsMcpCs

[English](README.md)

> 대상: 사용자용 문서입니다.
> 이 프로젝트는 100% AI가 만들었습니다.

Python Windows-MCP 포크를 C#으로 교체한 MCP 서버입니다.
기존 `~/.windows-mcp/config.toml`을 그대로 읽으므로 전송 방식, 호스트,
포트, 인증 키, 도구 제외, 인가 모드가 유지됩니다.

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

## 테스트

```cmd
dotnet run --project tests\WindowsMcpCs.Tests -c Release
```
