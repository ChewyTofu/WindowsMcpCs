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
  기본값은 config 파일에서 가져옵니다.
- `auth [--force]`: 인증 키 발급/재발급. 값은 출력하지 않습니다.

엔드포인트는 `POST /mcp`(Streamable HTTP JSON-RPC)와
바이너리 전송 `/files`, `/files/batch/upload`, `/files/batch/download`이며,
기존 VM 클라이언트와 와이어 호환입니다.

## 도구

기존 21개 도구(ControlStatus, Batch, App, DisplayInventory, PowerShell,
FileSystem, Snapshot, Screenshot, Click, Type, Scroll, Move, Shortcut,
Wait, WaitFor, Scrape, MultiSelect, MultiEdit, Clipboard, Notification,
Terminal)에 해시 도구 `HashId`가 모듈(`src/HashId`)로 추가됐습니다.
GUI에는 해시 도구를 넣지 않았습니다.

도구 의미는 Python 포크 원본을 따릅니다. 예를 들어 Terminal의
`name`이 곧 `session_id`이고, WaitFor 조건은 문서화된 다섯 개
(text_exists, active_window, element_exists, element_enabled,
focused_element)만 받습니다.

해시 도구의 등록 파일 위치는 config의 `[hash_id] registry_root` 또는
호출 인자 `registry_root`로 지정합니다. 읽기 명령
(check/get/expand/new-id)은 권한 설정이 필요 없고, 쓰기 명령은
`HashId.<명령>` 인가 규칙을 따릅니다.

## 인가

Python 포크와 같은 모양입니다. 잎 키(예: `FileSystem.write`),
`allow`/`allow+control`/`ask`/`ask+control`/`deny`, 규칙 없음은 거부,
`Terminal.start/send`는 `PowerShell` 규칙을 따르고, Batch 단계마다
인가가 적용됩니다. `ask`는 로컬 승인 창을 띄우며 시간 초과는 승인이
아닙니다. config는 호출마다 다시 읽고, 읽을 수 없으면 닫힌 쪽으로
실패합니다.

## 알려진 차이 (Python 포크 대비)

- 데스크톱 제어 동의 오버레이/카운트다운과 가상 데스크톱(VDM) 처리는
  재현하지 않았습니다. 제어 소유권은 바깥 호출이 끝나면 즉시 해제됩니다.
- Terminal 보이는 미러/대화형 창은 재현하지 않았습니다.
  `visible=true`는 숨김 실행임을 결과에 명시합니다.
- Snapshot의 주석(annotation) 이미지와 DOM 수집은 재현하지 않았습니다.
  UI 트리와 스크린샷은 제공합니다.
- config GUI는 아직 이 솔루션이 아니라 기존 Windows-MCP의
  `tools/WindowsMcpConfigGui`를 씁니다. config 파일 형식이 같아서
  그대로 동작합니다.
- Registry/Process 도구는 기존 config에서 제외돼 있어 구현하지 않았습니다.
  제외를 풀어도 도구가 없으므로 알 수 없는 도구로 거부됩니다.

## 테스트

```cmd
dotnet run --project tests\WindowsMcpCs.Tests -c Release
```
