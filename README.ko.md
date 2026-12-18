<!-- h:c3a398 -->
# WindowsMcpCs

[English](README.md)

> 이 프로젝트는 100% AI가 만들었습니다.

> 대상: 사용자용 문서입니다.

이 프로젝트는 upstream인 [CursorTouch/Windows-MCP](https://github.com/CursorTouch/Windows-MCP)의 Python 구현을 C#으로 포팅해 이어가는 MCP 서버입니다.
원래 프로젝트의 도구와 동작을 이어가면서 PC 데스크톱 도구와 명령 실행을 제공합니다.
기존 `%USERPROFILE%\.windows-mcp\config.toml`을 그대로 읽으므로 전송 방식, 호스트, 포트, 인증 키, 도구 제외, 인가 모드가 유지됩니다.
연결 과정은 [local-connection-log.ko.md](https://github.com/ChewyTofu/muse-local-setup-log/blob/main/GenDocs/Agent/local-connection-log.ko.md)를 참고하세요.
이 문서는 그 과정을 반복하지 않습니다.
도구별 인자와 호출 방법은 이 문서에 복사하지 않습니다.
그 원본은 서버가 `tools/list`로 주는 도구 설명과 `inputSchema`입니다.

<!-- h:757e67 -->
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
    Tools --> Cmd["명령<br/>터미널 세션·Batch"]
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

<!-- h:10b31e -->
## 실행

서버와 config GUI, 테스트는 `net10.0-windows`를, 클라이언트와 HashId 모듈은 `net10.0`을 대상으로 합니다.
빌드에는 `net10.0`을 대상으로 할 수 있는 .NET SDK(10 이상)가 필요합니다.
2026-12-18 확인에서 이 PC의 SDK는 11.0.101이었습니다.
실행 파일은 프레임워크 종속이라 실행에는 .NET 10 런타임이 필요하고, 서버는 ASP.NET Core와 WindowsDesktop 런타임 10도 함께 필요합니다.

```cmd
dotnet build WindowsMcpCs.slnx -c Release
src\WindowsMcpCs\bin\Release\net10.0-windows\windows-mcp-cs.exe serve
```

- `serve [--config <경로>] [--port <n>] [--host <h>]`: MCP 서버 실행.
  기본값은 config 파일에서 가져옵니다. 전송 방식은 config/CLI대로
  `stdio`, `sse`, `streamable-http`를 지원하고, TLS·stateless·OAuth·
  IP 허용 목록·CORS·TrustedHost 설정도 같은 의미로 동작합니다.
  비루프백 주소에 인증 없이 바인딩하면 시작을 거부합니다
  (`--allow-insecure-remote`로만 허용).
  백그라운드 실행(사용자에게 보이는 콘솔 창 없이 숨김·분리 실행)은
  기본값 `false`라 시작을 거부합니다. 허용하려면 config GUI Server
  탭의 Background run을 켜거나 config `[server]`에
  `allow_background = true`를 적으십시오. CLI·환경변수 우회는
  없습니다. `install`(로그인 시 백그라운드 시작 등록)도 같은 허용이
  필요합니다.
- `auth [--force]`: 인증 키를 발급하고
  키와 클라이언트 설정 JSON을 출력합니다. config의 서버 설정을
  다시 쓰므로 실행 전에 확인하십시오.
- `install`/`uninstall`: 클라이언트 등록 명령입니다.

HTTP 엔드포인트는 `/mcp`(Streamable HTTP/SSE JSON-RPC)와
바이너리 전송 `/files`, `/files/batch/upload`, `/files/batch/download`이며,
기존 VM 클라이언트와 와이어 호환입니다. `/files`도 파일마다
`FileSystem.read`/`FileSystem.write` 인가를 거칩니다.

<!-- h:38a8e1 -->
## 설정 키, CLI 옵션, 환경 변수

서버 설정 파일은 기본적으로 `~/.windows-mcp/config.toml`이며, `serve --config <경로>`로 다른 파일을 지정합니다.
같은 항목이 여러 곳에 있으면 CLI 옵션이 환경 변수보다, 환경 변수가 config 파일보다, config 파일이 코드 기본값보다 우선합니다.
단, `[server] allow_background`는 CLI·환경 변수 우회가 없어 config 파일(또는 config GUI)에서만 정합니다.
비밀 값(`auth_key`, `oauth_client_secret`)은 이름만 적고 값은 문서에 적지 않습니다.
TrustedHost 목록은 별도 키가 아니라 바인딩한 host에서 자동으로 정해집니다.

config 파일이 읽는 키와 코드 기본값은 다음과 같습니다.

| 섹션 | 키 | 기본값 |
| --- | --- | --- |
| `[server]` | `transport`(`stdio`/`sse`/`streamable-http`), `host`, `port` | `stdio`, `localhost`, `8000` |
| `[server]` | `allow_insecure_remote`, `allow_background`, `stateless_http` | 모두 `false` |
| `[server]` | `auth_key`, `ssl_certfile`, `ssl_keyfile` | 없음(TLS는 인증서와 키를 함께 지정) |
| `[server]` | `language` | `en`(`auto`나 `zh-CN` 같은 태그도 가능) |
| `[security]` | `ip_allowlist`, `cors_origins` | 빈 목록(제한 없음, CORS 헤더 없음) |
| `[security]` | `oauth_client_id`, `oauth_client_secret` | 없음(둘 다 있어야 OAuth 켜짐) |
| `[tools]` | `exclude` | 빈 목록 |
| `[control]` | `enabled`, `idle_timeout_seconds`, `consent_countdown_seconds` | `true`, `0.1`, `10` |
| `[terminal]` | `default_shell`(`cmd`/`powershell`) | `cmd` |
| `[hash_id]` | `registry_root` | 없음(호출 인자 `registry_root`로도 지정) |
| `[authorization]` | `active_mode`와 모드별 규칙(`extends`, `delay_seconds`, `approval_timeout_seconds`, `on_timeout` 등) | [config GUI 문서](GenDocs/User/windows-mcp-config-gui.ko.md)가 원본 |

`serve` CLI 옵션은 `--transport`, `--host`, `--port`, `--debug`, `--config`, `--auth-key`, `--allow-insecure-remote`, `--ip-allowlist`, `--tools`, `--exclude-tools`, `--cors-origins`, `--ssl-certfile`, `--ssl-keyfile`, `--oauth-client-id`, `--oauth-client-secret`, `--stateless-http`, `--control`/`--no-control`, `--control-idle-timeout`, `--language`, `--help`입니다.
`--tools`는 켤 도구를 명시하는 목록으로 `--exclude-tools`보다 우선합니다.
`install` 옵션은 `--transport`(기본 `streamable-http`), `--host`(기본 `127.0.0.1`), `--port`(기본 `8000`), `--force`이고, `auth` 옵션은 `--transport`(기본 `sse`), `--host`(기본 `0.0.0.0`), `--port`(기본 `8000`), `--with-tls`, `--force`입니다.
`uninstall`은 `--help`만 받습니다.
config GUI의 New 기본값(`streamable-http`, `0.0.0.0`, `8000`)은 위 코드 기본값과 다르며, 새 config를 만들 때만 적용됩니다.

`serve` 옵션을 대신하는 환경 변수는 `WINDOWS_MCP_AUTH_KEY`, `WINDOWS_MCP_IP_ALLOWLIST`, `WINDOWS_MCP_TOOLS`, `WINDOWS_MCP_EXCLUDE_TOOLS`, `WINDOWS_MCP_CORS_ORIGINS`, `WINDOWS_MCP_SSL_CERTFILE`, `WINDOWS_MCP_SSL_KEYFILE`, `WINDOWS_MCP_OAUTH_CLIENT_ID`, `WINDOWS_MCP_OAUTH_CLIENT_SECRET`, `WINDOWS_MCP_STATELESS_HTTP`, `WINDOWS_MCP_CONTROL`, `WINDOWS_MCP_CONTROL_IDLE_TIMEOUT`, `WINDOWS_MCP_LANGUAGE`입니다.
`WINDOWS_MCP_DEBUG`를 `1`/`true`/`yes`/`on`으로 두면 `--debug`와 같은 상세 로그가 켜집니다.

환경 변수로만 정하는 동작 조정 값도 있습니다.
`WINDOWS_MCP_DISABLE_FLASH`와 `WINDOWS_MCP_WATCHDOG`는 각각 캡처 플래시 끄기와 제어 감시 켜기이며 기본값은 꺼짐입니다.
`WINDOWS_MCP_SCREENSHOT_BACKEND`(기본 `auto`), `WINDOWS_MCP_SCREENSHOT_SCALE`(기본 `1.0`), `WINDOWS_MCP_MAX_IMAGE_SIZE`(기본 `1920x1080`, `none`/`off`/`0`이면 제한 없음)가 스크린샷을 조정합니다.
`WINDOWS_MCP_MAX_TREE_ELEMENTS`(기본 `500`), `WINDOWS_MCP_EXCLUDE_PROCESSES`(쉼표 구분 프로세스 이름), `WINDOWS_MCP_MERGE_WORD_NODES`(기본 꺼짐)가 UI 트리 캡처를 조정합니다.
`WINDOWS_MCP_UIA_TRANSACTION_TIMEOUT_MS`는 코드가 읽지만 현재 .NET 구현에서는 적용되지 않으므로, 값을 바꿔도 동작이 달라지지 않습니다.

해시 도구 CLI 옵션은 `--registry-root <폴더>`(명령 앞), `define`의 `--repo <저장소>`, `--audience <agent|user>`(기본 `agent`), `--id <해시>`, `expand`/`substitute`의 `--write`, `convert`/`assign`의 `--pair <파일>`과 `--substitute`입니다.

<!-- h:306ca0 -->
## 클라이언트

`client/`에는 이 서버를 호출하는 에이전트 클라이언트 `WindowsMcpClient`가 있습니다.
`net10.0`이라 플랫폼에 묶이지 않으며, 서버와 따로 빌드합니다.

```cmd
dotnet build client\WindowsMcpClient.csproj -c Release
client\bin\Release\net10.0\WindowsMcpClient.exe --endpoint https://<호스트>/mcp list-tools
```

- 엔드포인트는 `--endpoint`, 환경 변수 `WINDOWS_MCP_ENDPOINT`,
  또는 `--config <파일>`의 JSON(`endpoint`, `token`, `tokenEnv`, `timeoutSeconds`,
  `credentialSource`, `museConnectorName`, `museAuthdSocket`, `proxy`)으로 줍니다.
  `--config`를 생략하면 `~/.windows-mcp/client.json`이 있을 때 그 파일을 읽습니다.
  주소와 포트를 코드나 문서에 하드코딩하지 않고 실제 config와 연결 상태에서 가져옵니다.
  같은 PC에서 부를 때는 `http://127.0.0.1:<config의 포트>/mcp` 형태입니다.
- 자격 증명 기본 경로는 서버가 config 파일에서 `auth_key`를 읽는 것과 같게,
  클라이언트 설정 파일의 `token` 항목입니다.
  우선순위는 설정 파일 토큰, 그다음 환경 변수 토큰입니다.
  환경 변수 이름은 기본 `WINDOWS_MCP_TOKEN`이고 `--token-env <이름>`으로 바꿉니다.
  `--credential-source env`를 명시하면 환경 변수에서만 읽습니다.
  토큰 값을 인자나 문서에 적지 않고, 토큰이 든 설정 파일은 저장소에 커밋하지 않습니다
  (`.gitignore`가 `client.json`, `windows-mcp-client.json`, `.windows-mcp/`를 막습니다).
  토큰이 없거나 어긋나면 서버가 HTTP 401을 반환합니다.
- 추가 경로로 `--credential-source muse-connector`가 있습니다.
  Muse 안에서만 동작하며, 커넥터 인증 소켓에서 대리 문자열을 받아
  Bearer 헤더로 보냅니다. 실제 키는 클라이언트가 보지 못하고,
  Muse 런타임이 등록된 호스트로 나가는 https 요청에서 교체합니다.
  대리 문자열은 파일에 캐시하지 않고 실행할 때마다 새로 받으며, 로그에 남기지 않습니다.
  커넥터 이름은 `--muse-connector-name`(기본 `custom.windows-mcp`),
  소켓 경로는 `--muse-authd-socket`(기본 환경 변수 `JARVIS_AUTHD_SOCK`,
  없으면 `/run/hatch/auth/authd.sock`)으로 바꿉니다.
  소켓이 없거나 자격 증명 배치가 Bearer 헤더가 아니면 명확한 오류로 실패합니다.
  프록시가 필요한 환경에서는 `--proxy <url>`(또는 환경 변수 `WINDOWS_MCP_PROXY`)로 줍니다.
- 제한 시간은 요청마다 기본 300초이며 `--timeout-seconds <초>`로 바꿉니다.
  클라이언트는 폴링하지 않습니다.
  요청 하나를 서버가 완료까지 붙잡고, 클라이언트 프로세스는 소켓 응답을 이벤트로 기다립니다.
  `Terminal` `run`과 `result`, 그리고 `Batch`에서는 HTTP 제한이 서버 완료 제한보다 길어지게 자동으로 늘립니다.
  호출자가 더 짧은 제한을 명시하면 그 제한을 존중하고 경고를 출력합니다.
  `run` 응답을 잃으면 명령을 재전송하지 않고, `run` 전에 상태 조회로 확보한 오프셋으로 `result`를 불러 회수합니다.
  순서가 필요한 작업은 순차 호출이나 서버 `Batch`를 씁니다.
  서로 독립인 호출만 `parallel --calls-file <json>`으로 한 클라이언트 프로세스 안에서 동시에 보내며, 결과는 제출 순서를 유지하고 하나가 실패해도 나머지 결과와 실패가 구분돼 돌아옵니다.
  결과는 기본으로 표준 출력에 즉시 반환합니다.
  큰 결과는 `--result-file <파일>`로 전체를 원자적으로 파일에 쓰고 표준 출력에는 파일 경로·크기·성공/실패 요약만 냅니다.
  기존 결과 파일은 기본으로 덮어쓰지 않으며, `--overwrite-result`를 명시할 때만 교체합니다.
  VM에서 백그라운드 실행 명령이 약 607초에 SIGTERM으로 종료된 관측이 반복됐습니다.
  보장된 한계값은 아니지만, 긴 대기는 한 번의 HTTP 대기를 구간으로 나눠 전체 제한 시간까지 `result`를 갱신 호출합니다.
  구간은 `--result-segment-seconds`로 바꾸는 기본 240초이며, 갱신은 같은 오프셋 기준 회수일 뿐 명령을 재실행하지 않습니다.
  전체 제한은 호출자가 `timeout_seconds`로 지정하고, 무한 대기는 없습니다.
  `batch` 안의 긴 `Terminal` `run`/`result` 단계도 같은 구간 갱신과 잘린 출력 자동 조립을 받습니다.
  클라이언트는 구간보다 긴 제한을 가진 단계를 서버 `Batch`에서 분리해 구간 갱신 경로로 실행하고, 나머지 단계는 원래 순서대로 서버 `Batch` 청크로 실행해 결과를 원래 인덱스로 합칩니다.
  청크 안의 짧은 `Terminal` 단계도 잘린 출력이 있으면 `result` 구간 조회로 자동 조립합니다.
  순서, `stop_on_error`, `expect`의 뜻은 유지되고, 실패 뒤 단계는 실행되지 않고 `skipped`로 보고됩니다.
  대신 화면 조작권은 전체 `Batch` 동안 유지되지 않고 부분 사이에 풀리며, 각 부분은 따로 인가됩니다.
  `Batch`에 `timeout_seconds`나 `max_text_chars_per_call`·`max_total_text_chars`를 명시하면 호출자 상한을 존중해 한 번의 서버 `Batch` 요청으로 그대로 실행하므로 구간 갱신·자동 조립 대상이 아니며, 시간 초과 시 서버가 단계를 죽이는 의미도 그대로 유지됩니다.
  그 경우 긴 `Terminal` 작업은 `call-tool`이나 `parallel`로 보냅니다.
- 정의된 동작(2026-12-18 검사에서 확정, `tests/WindowsMcpClient.Tests`가 고정합니다):
  알 수 없는 명령·옵션, 중복 옵션, 명령에 맞지 않는 옵션(`download`의 `--overwrite` 등)은
  네트워크나 자격 증명 조회 전에 오류로 거부합니다.
  같은 항목은 CLI 옵션이 설정 파일보다 우선합니다.
  설정 파일이 깨졌거나 키·타입이 틀리면 파일 내용(토큰 포함 가능)을 출력하지 않고
  위치만 알려 오류로 거부합니다.
  빈 토큰은 없는 것으로 취급해 다음 경로로 넘어가고, 공백이 든 토큰은 거부합니다.
  엔드포인트와 프록시는 사용자 정보·쿼리·프래그먼트 없는 절대 http/https URL이어야 합니다.
  환경 변수 프록시는 자동으로 쓰지 않고 `--proxy`나 `WINDOWS_MCP_PROXY`로 명시한 것만 씁니다.
  리다이렉트는 따라가지 않습니다.
  로컬 입력 파일(인자·호출·목록 파일)은 서버에 붙기 전에 읽고 검증합니다.
  목록 파일은 비어 있거나 `local_path`·`remote_path`가 중복되면 거부합니다.
  다운로드는 임시 파일에 받아 sha256을 확인한 뒤에만 기존 파일을 교체하므로,
  실패하거나 잘린 다운로드가 기존 파일을 파괴하지 않습니다.
  서버가 오류 본문에 토큰을 되돌려 보내도 클라이언트 출력에서는 가려집니다.
  클라이언트 테스트는 `dotnet run --project tests\WindowsMcpClient.Tests -c Release`로 실행합니다.

```cmd
client\bin\Release\net10.0\WindowsMcpClient.exe --endpoint https://<호스트>/mcp call-tool --name <도구> --arguments-file <인자.json>
client\bin\Release\net10.0\WindowsMcpClient.exe --endpoint https://<호스트>/mcp batch --calls-file <호출.json>
client\bin\Release\net10.0\WindowsMcpClient.exe --endpoint https://<호스트>/mcp parallel --calls-file <독립호출.json>
client\bin\Release\net10.0\WindowsMcpClient.exe --endpoint https://<호스트>/mcp upload --local-path <파일> --remote-path <경로> [--overwrite]
client\bin\Release\net10.0\WindowsMcpClient.exe --endpoint https://<호스트>/mcp download --remote-path <경로> --local-path <파일>
client\bin\Release\net10.0\WindowsMcpClient.exe --endpoint https://<호스트>/mcp upload-many --manifest-file <목록.json> [--overwrite]
client\bin\Release\net10.0\WindowsMcpClient.exe --endpoint https://<호스트>/mcp download-many --manifest-file <목록.json>
```

`batch`는 서버의 `Batch` 도구를 호출합니다.
호출 파일은 호출 배열이거나 `Batch` 인자 객체입니다.
묶음 전송 목록 파일은 `[{"local_path": "...", "remote_path": "..."}]` 형태입니다.
도구별 인자의 원본은 `list-tools`가 주는 도구 설명과 `inputSchema`입니다.

인증 포함 동작은 2026-12-18에 실제 서버 바이너리와 임시 config, 더미 키로 띄운
별도 테스트 인스턴스에서 확인했습니다.
`list-tools`, `--config` JSON, `call-tool`, `batch`, `upload`, `download`,
`upload-many`, `download-many`가 모두 성공했고 전송 파일은 sha256이 일치했습니다.
토큰이 없거나 어긋난 `list-tools`와 토큰 없는 `upload`는 거부됐습니다.
실행 중인 서버와 실제 토큰의 조합은 확인 범위에 없으며,
그 확인은 사용자가 설정 파일이나 환경 변수에 실제 토큰을 설정해야 합니다.
대신 2026-12-18에 Muse VM에서 SDK 11.0.101로 이 클라이언트(`net10.0`)를 빌드해
`--credential-source muse-connector`로 실행 중인 서버에 붙는 것을 확인했습니다.
`list-tools` 22개, `batch`(ControlStatus와 HashId check), 파일 업로드·다운로드
sha256 일치가 성공했습니다. 설정 파일 토큰과 환경 변수 토큰에 더미 값을 넣은
호출은 HTTP 401로 거부됐습니다.

새 클론 빌드는 2026-12-18에 로컬 저장소를 임시 폴더로 새로 클론해 확인했습니다.
클론 직후에는 `bin`, `obj`, 실행 파일이 없었고,
위 실행 절의 솔루션 빌드와 이 절의 클라이언트 빌드가 모두 성공해
실행 파일이 문서에 적힌 경로에 생겼습니다.
같은 클론에서 테스트 러너 404개가 모두 통과하고 config GUI self-test도 성공했으며,
빌드 뒤 클론의 git 작업 트리는 깨끗했습니다.
토큰 없는 클라이언트 `list-tools`는 실행 중인 로컬 서버에서 HTTP 401로 거부됐습니다.

<!-- h:a21647 -->
## 왜 바꿨는지

기존 구조는 도구를 켜고 끄는 수준이었습니다.
같은 도구 안에서도 읽기처럼 안전한 호출과 삭제·명령 실행처럼 위험한 호출을 나눌 수 없었습니다.
화면 조작 동의도 호출별 승인과는 다른 문제였고, `relaxed`/`balanced`/`strict` 정책은 그 둘을 한 단계로 뭉뚱그렸습니다.
설정을 텍스트로 직접 고치는 방식 역시 모드와 상속이 늘어나면 실수하기 쉬웠습니다.
큰 바이너리 파일은 MCP JSON에 실어 보내기 부적합했습니다.

그래서 다음을 바꿨습니다.

- **호출별 권한**: 도구와 도구 모드마다 `allow`, `allow+control`, `ask`, `ask+control`, `deny`를 정합니다.
  `+control`은 GUI 조작 도구에만 쓰며, 파란 표시와 사용자 되찾기를 포함한 화면 조작권까지 요구합니다.
- **모드와 상속**: 상황별 모드를 만들고 `extends`로 상속합니다.
  상속 체인 어디에도 규칙이 없으면 거부됩니다.
  leaf 규칙과 프리셋을 포함한 config 모델의 원본은 [config GUI 문서](GenDocs/User/windows-mcp-config-gui.ko.md)입니다.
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
- **지속 터미널 세션 `Terminal`**: cmd/PowerShell 프로세스를 서버 안에 계속 살려 두어 `cd`와 환경변수, 오래 실행되는 프로그램이 다음 호출까지 유지됩니다.
  세션은 기본으로 한 방향 표시인 mirror 창을 열어 사람이 눈으로 볼 수 있게 하고, `visible=false`면 창 없이 엽니다.
  서브에이전트는 작업이 끝나면 자기 세션을 닫아 mirror 창이 남지 않게 하고, 메인·사용자 확인용 세션은 재사용을 위해 유지합니다.
  mirror 창 제목에는 세션 ID, 셸, cwd, 소유자가 표시되고, 창은 세션 `close`, 셸 종료, 서버 종료 때 함께 닫힙니다.
  서버가 강제 종료돼 mirror 창이 남으면, 다음 서버 시작 때 이전 서버가 남긴 고아 mirror 창을 자동으로 정리합니다.
  먼저 `list`로 살아 있는 세션을 확인해 재사용하는 것이 규칙입니다.
  `open`은 기본값 `reuse=true`로 같은 이름의 세션, 또는 이름이 없으면 같은 셸·cwd·소유자·표시 여부의 살아 있는 세션을 그대로 반환해 세션과 mirror 창이 쌓이지 않습니다.
  병렬 에이전트는 서로 다른 이름이나 `owner`를 지정해 세션을 분리하고, 반드시 새 세션이 필요하면 `reuse=false`를 명시합니다.
  실제 콘솔 창을 공유하는 interactive 모드는 제거됐습니다.
  `window_mode="interactive"`를 주면 제거됐다는 오류가 돌아오고, 상태 결과의 `window_mode`와 helper 필드도 없어졌습니다.
  `run`는 세션 시작 때 설치되는 셸 통합(OSC 133 프롬프트 신호: PowerShell 프롬프트 함수, cmd `PROMPT` 문자열)이 완료를 알릴 때 출력과 `completed`를 돌려줍니다.
  종료 코드 `command_exit_code`는 PowerShell에서만 오며, cmd 프롬프트 문자열에는 종료 코드가 없어 `null`입니다.
  세션 안에서 프롬프트를 바꾸면 완료 신호가 깨집니다.
  완료 대기는 `timeout_seconds`로 제한하며 기본값은 300초입니다.
  `wait_seconds`는 같은 제한의 옛 이름이며, 더 이상 출력이 조용해질 때까지 기다린다는 뜻이 아닙니다.
  제한을 넘으면 그때까지 출력과 `completed=false`, `timed_out=true`, `running=true`를 돌려주고 명령은 세션에서 계속 실행됩니다.
  정상 흐름은 `open`·`list`·`run`·`close`만으로 이뤄집니다.
  `result`는 평소 에이전트 흐름용이 아니라 클라이언트 내부 복구·구간 갱신 경로입니다.
  클라이언트가 죽은 경우의 수동 회수를 위해 모드 자체는 유지합니다.
  `result` 모드는 명령을 다시 보내지 않고 시작 오프셋부터 완료까지 기다려 출력과 종료 코드를 회수합니다.
  오프셋은 제어 문자열을 걷어낸 깨끗한 출력 버퍼 기준입니다.
  `run`과 기본 `result`는 자기 명령 구간을 소비합니다.
  완료 반환 시 소비 커서(`consume_cursor`)가 완료 지점까지 전진해 다음 `run`과 기본 `result`가 소비된 구간을 다시 내보내지 않습니다.
  보관 버퍼 자체는 상한 안에서 유지되므로, 명시 오프셋 `result`로는 소비된 구간도 재조회할 수 있습니다.
  보관 상한(`[terminal] buffer_chars`, 기본 세션당 100만 문자, config GUI에서 10000 문자 단위로 수정)을 넘어 실제로 버려진 오래된 구간은 `output_lost=true`와 `lost_from_offset`/`lost_to_offset`으로 표시되며, 단순 구간 반환의 `truncated=true`와 구분됩니다.
  한 번의 `run`/`result` 응답 상한은 `max_output_chars`로 호출자가 바꿀 수 있고, 호출자가 정하지 않으면 `[terminal] max_output_chars`(기본 50000, config GUI에서 10000 문자 단위로 수정)가 기본값입니다.
  두 설정 모두 10000의 양의 배수가 아니면 명시 오류이며, 서버 재시작 없이 다음 터미널 세션 호출부터 적용됩니다.
  잘린 응답은 `offset`, `next_offset`, `output_end_offset`, `has_more`를 담으며, `result`에 `offset=next_offset`을 지정해 구간을 나눠 받으면 전체 출력을 복원할 수 있습니다.
  클라이언트는 호출자가 `max_output_chars`를 명시하지 않은 경우에만 구간을 자동 조회해 전체 출력을 조립하며, `batch` 안의 `Terminal` 단계도 같습니다.
  호출자가 명시한 상한은 존중하며 자동 조회로 넘기지 않고, `truncated`와 다음 오프셋을 그대로 보고합니다.
  원본 스트림 바이트 위치가 아니며, `run`·`result`가 모두 같은 깨끗한 버퍼를 읽습니다.
  `run` 시간 초과 뒤나 응답을 잃은 뒤에는 `command_id`로 `result`를 부르는 것이 기본 복구 경로입니다.
  `run`는 호출자가 지정한 `command_id`를 받을 수 있고, 클라이언트는 보내기 전에 ID를 만들어 응답을 잃어도 같은 ID로 회수합니다.
  같은 세션에서 중복 `command_id`는 거부됩니다.
  명령 기록에는 개수 상한이 없습니다.
  기록은 그 출력 구간이 보관 버퍼에 남아 있는 동안 유지되고, 구간이 버퍼 앞부분에서 밀려나 유실될 때 함께 만료되며, 만료됐거나 없는 ID는 명시 오류입니다.
  오프셋 지정 `result`는 보조 경로로 유지됩니다.
  명령 기록 상태는 `running`, `completed`, `delivered`로 구분되고, `result` 응답의 `already_delivered`가 이미 전달된 기록인지 표시합니다.
  서버는 클라이언트 수신 여부를 알 수 없어 완전한 중복 차단은 불가능합니다.
  응답 유실 회수를 위해 보관 범위 안에서는 이미 전달된 출력도 재조회할 수 있습니다.
  `run` 진행 중 `result`를 병렬 호출하면 같은 완료 이벤트를 기다리며, 중복 반환이 있을 수 있습니다.
  연결이 끊겨도 셸 명령은 죽지 않고 세션 버퍼와 완료 기록이 출력을 보관합니다.
  서버 자체가 재시작돼 세션 버퍼가 사라진 경우에는 결과를 알 수 없으며, 명령을 자동 재실행하지 않습니다.
  같은 세션의 완료 대기 `run`는 도착 순서대로 직렬화되고, 다른 세션과 다른 도구 요청은 긴 `run` 중에도 병렬로 처리됩니다.
  서브에이전트가 병렬로 일할 때는 각 에이전트가 자기 클라이언트를 돌리고 세션을 에이전트별로 분리 배정합니다.
  같은 세션을 공유하면 명령 순서와 출력 귀속이 보장되지 않습니다.
  `timeout_seconds=0`을 명시하면 입력만 하고 즉시 돌아옵니다.
  여러 줄 명령은 한 단위로 실행돼 전체가 끝난 뒤 돌아오며, 다음 `run`은 앞선 시간 초과·입력 전용 명령의 완료를 먼저 배출해 그 출력을 자기 결과로 반환하지 않습니다.
  배출에 제한 시간을 다 쓰면 새 명령은 보내지 않고 `sent=false`로 돌아옵니다.
  터미널 세션 `open`/`run`은 명시 leaf 규칙(`Terminal.open`/`Terminal.run`)이 우선하고, 없으면 `PowerShell` 규칙을 따릅니다.
  Development 기본값은 `Terminal.open`/`Terminal.run`과 `PowerShell`을 모두 명시적으로 `allow`합니다.
  구형 config의 `Terminal.start`/`send`/`read`/`wait`/`status` 규칙은 각각 `open`/`run`/`result`/`result`/`list`로 마이그레이션됩니다.
- **일회성 `PowerShell` 도구**: 터미널 세션과 구분되는 예외 경로입니다.
  호출마다 PowerShell 프로세스를 띄워 명령 하나를 실행하고 종료하므로 세션 상태가 남지 않습니다.
  평소 명령 실행은 터미널 세션이 기본이고, 일회성 도구는 세션 문제 원인 확인처럼 상태가 필요 없는 경우에만 씁니다.
- **가려진 창 캡처 `Screenshot`**: 지정한 창만 다른 창에 가려져 있어도 캡처합니다.
  최소화된 창은 명시 없이는 조용히 복원하지 않으며, 권한은 기존 `Screenshot` 규칙을 따릅니다.
- **화면 조작권 자동 해제**: 바깥 호출이 끝나는 즉시 조작권이 사라집니다.
  `Batch` 안에서는 단계 사이에 풀리지 않고 `Batch` 호출이 끝날 때 해제됩니다.
  사용자가 되찾는 방법은 `Ctrl+Alt+Shift+Backspace`뿐입니다.
  마우스 이동·버튼·휠 입력과 일반 키보드 입력은 조작권을 풀지 않고, 사용자 상태로 만들거나 다음 획득을 막지도 않습니다.
  동의 카운트다운 중 입력하면서 승인해도 획득이 막히지 않습니다.
- **콘솔 로그**: 도구 호출, Batch 단계, Terminal 세션, 파일 전송을 서버 콘솔에 남깁니다.
  비밀값은 가려집니다.

<!-- h:08b257 -->
## 도구

데스크톱 확인·조작, 명령 실행, 파일, 클립보드 등 기존 도구 전부에 해시 도구 `HashId`가 모듈(`src/HashId`)로 추가됐습니다.
Process/Registry는 config의 `[tools] exclude`에 넣으면 목록에서 빠지며, 제외를 풀면 동작합니다.
GUI에는 해시 도구를 넣지 않았습니다.
도구 목록과 의미·기본값·반환 문구·오류 코드의 원본은 서버가 `tools/list`로 주는 도구 설명과 이 저장소의 도구 정의·테스트입니다.

해시 도구의 원본 문서는 JSON(`order`와 해시 키 `sections`)이고,
`render`로 출력하는 마크다운에도 절 해시가 제목 앞줄
`<!-- h:해시 -->` 주석으로 표시되며 본문 참조 `[[h:해시]]`도 그대로 보입니다.
등록 파일 위치는 config의 `[hash_id] registry_root` 또는
호출 인자 `registry_root`로 지정합니다. 읽기 명령
(check/get/expand/new-id/render)은 권한 설정이 필요 없고, 쓰기 명령은
`FileSystem.write` 인가 규칙을 따릅니다.
별도 `HashId.*` 규칙은 없습니다.

<!-- h:288099 -->
## 인가

도구와 도구 모드마다 `allow`/`allow+control`/`ask`/`ask+control`/`deny` 중 하나를 정하고, 규칙이 없으면 거부됩니다.
`Terminal.open/run`는 `PowerShell` 규칙을 따르고, Batch 단계마다 인가가 적용됩니다.
`ask` 승인 창이 열려 있는 동안에는 ControlStatus 외 호출이 거부되고, 승인 창은 마스킹된 인자를 보여주며 Enter로 승인되지 않습니다.
인가 설정은 호출마다 다시 읽고, 파일이 사라지거나 깨지면 닫힌 쪽으로 실패합니다.
leaf 규칙, 상속, 프리셋, 최종값 해석을 포함한 config 모델의 원본은 [config GUI 문서](GenDocs/User/windows-mcp-config-gui.ko.md)입니다.

데스크톱 제어 소유권은 동의 카운트다운(기본 10초)과 오버레이 표시를 거치며, `Batch` 동안 유지되고 Ctrl+Alt+Shift+Backspace로 사용자가 되찾습니다.
오버레이는 화면 가장자리에서 안쪽으로 옅어지는 글로우이며 밝기가 호흡하듯 변하고, 상태는 색으로 구분합니다.
파란색은 AI가 제어 중, 호박색은 동의나 사용자 되찾기 대기 중이며, 캡처 플래시는 별도의 주황빨강 글로우입니다.

<!-- h:e5b7c4 -->
## GUI로 설정 파일을 생성합니다

설정의 기준은 이 저장소 `tools/WindowsMcpConfigGui`의 C# GUI입니다.
GUI에서 모드와 도구별 권한을 정하고 저장하면 서버가 그 config를 읽어 동작합니다.
권한 변경은 다음 호출 전에 다시 읽으므로 서버 재시작이 필요 없습니다.
Server 탭 변경은 서버 시작 때 읽으므로 재시작이 필요합니다.
단, `[terminal] default_shell` 변경은 재시작 없이 다음 `Terminal` 세션부터 적용됩니다.
자세한 사용법은 [Windows-MCP Authorization Config GUI](GenDocs/User/windows-mcp-config-gui.ko.md)를 참고하세요.

아래는 실제 config를 연 Authorization 탭입니다.
왼쪽에서 모드를 고르고, 오른쪽 표에서 도구별 권한과 최종값을 확인합니다.

![config GUI Authorization 탭](GenDocs/images/config-gui-authorization.png)

<!-- h:f8881a -->
## 알려진 제한

- Firefox IA2 DOM 폴백은 재현하지 않았습니다. Chromium 계열 DOM과
  UIA 트리는 제공합니다.
- 퍼지 매칭(App 실행/전환, Process 목록)은 근사 구현이라 경계에서 다를 수 있습니다.

<!-- h:6a3365 -->
## 문서 목록

- 사용자용: [Windows-MCP Authorization Config GUI](GenDocs/User/windows-mcp-config-gui.ko.md): config GUI 사용법입니다.
- 에이전트용: [포팅 검증](GenDocs/Agent/port-verification.ko.md): 도구·구조 변경 뒤의 검증 절차입니다.
- 에이전트용: [검증 체크리스트](GenDocs/Agent/verification-checklist.ko.md): 이 저장소 고유의 커밋 전 확인 항목입니다.
- 에이전트용: [upstream 반영 기록](GenDocs/Agent/upstream-log.ko.md): upstream 커밋의 반영 여부와 이유입니다.
- 에이전트용: [문제 해결](GenDocs/Agent/troubleshooting/windows-mcp.ko.md): 확인된 문제의 원인과 우회 방법입니다.
- 에이전트용: [AGENTS.ko.md](AGENTS.ko.md): 에이전트용 규칙과 이 저장소의 구조·경계입니다.

<!-- h:9969ad -->
## 테스트

```cmd
dotnet run --project tests\WindowsMcpCs.Tests -c Release
```
