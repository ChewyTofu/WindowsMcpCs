<!-- h:a6aae7 -->
# AGENTS.ko.md

[English](AGENTS.md)

> 이 프로젝트는 100% AI가 만들었습니다.

> 대상: 에이전트용 문서입니다.

<!-- h:bcccc6 -->
## 공통 규칙

- 최상위 작업 규칙은 [작업 규칙](https://github.com/ChewyTofu/muse-local-setup-log/blob/main/GenDocs/Agent/work-rules.ko.md)입니다.
- 공통 문서 규칙과 공통 git 규칙은 [muse-local-setup-log AGENTS.ko.md](https://github.com/ChewyTofu/muse-local-setup-log/blob/main/AGENTS.ko.md)를 참조합니다.
  git 규칙은 그 문서의 Git 절입니다.
- 이 저장소는 최상위 규칙을 따르고, 아래에는 이 저장소 고유 규칙만 따로 추가로 적습니다.
  고유 규칙이 최상위 규칙과 충돌하면 최상위 규칙을 우선합니다.
- 공통 규칙을 이 문서에 복사하지 않습니다.
- 작업 전에 muse-local-setup-log의 `AGENTS.ko.md`, `GenDocs/Agent/work-rules.ko.md`, 이 문서를 실제로 읽습니다.

<!-- h:39f9db -->
## 이 프로젝트의 구조

- 이 저장소는 PC 데스크톱 도구와 명령 실행을 제공하는 C# MCP 서버 저장소입니다.
  upstream인 CursorTouch/Windows-MCP의 Python 구현을 C#으로 포팅해 이어갑니다.
  도구 의미의 원본은 이 저장소의 도구 정의(`src/WindowsMcpCs/Mcp/tool-definitions.json`)와 테스트입니다.
  새로 구현하면서 모드·조건·반환 필드를 지어내지 말고 도구 정의와 테스트를 함께 갱신합니다.
- `src/WindowsMcpCs`: MCP 서버 본체입니다.
  `Mcp/`(디스패처·Batch·도구 정의), `Tools/`(도구 구현), `Authorization/`(config·인가), `Desktop/`(Win32·스크린샷·UIA), `Files/`(`/files` 전송)로 모듈과 폴더를 나눕니다.
- `src/HashId`: 해시 도구 모듈입니다.
  원본 문서는 JSON(`order`와 해시 키 `sections`)이고, `render`로 출력하는 마크다운에도 절 해시가 제목 앞줄 `<!-- h:해시 -->` 주석으로 표시됩니다.
  본문 문자열 대체 표기는 `[[h:해시]]`이며, 마크다운에 그대로 출력됩니다.
  서버와 코드가 섞이지 않게 별도 프로젝트로 유지합니다.
  해시 도구 자체의 화면은 GUI에 넣지 않습니다.
  쓰기 명령 인가는 `FileSystem.write` 규칙을 따르고, 읽기 명령은 권한 설정이 필요 없습니다.
- `client/WindowsMcpClient.csproj`: 서버를 호출하는 에이전트 클라이언트입니다.
  `net10.0` 플랫폼 무관이며 `dotnet build client\WindowsMcpClient.csproj -c Release`로 따로 빌드합니다.
  명령은 `list-tools`, `call-tool`, `batch`, `upload`, `download`, `upload-many`, `download-many`입니다.
  엔드포인트는 `--endpoint`·`WINDOWS_MCP_ENDPOINT`·`--config` JSON으로 가져옵니다.
  자격 증명 기본 경로는 클라이언트 설정 파일(`--config`, 생략 시
  `~/.windows-mcp/client.json`)의 `token` 항목이고, 환경 변수 토큰
  (기본 `WINDOWS_MCP_TOKEN`, `--token-env`로 변경)은 후순위입니다.
  추가 경로 `--credential-source muse-connector`는 Muse 안에서만
  커넥터 대리 문자열을 실행할 때마다 새로 받아 Bearer 헤더로 씁니다.
  실제 키는 클라이언트가 보지 못하고 대리 문자열을 캐시·기록하지 않습니다.
  제한 시간은 요청마다 기본 300초이며 `--timeout-seconds`로 바꿉니다.
  실행 예시의 원본은 [README 클라이언트 절](README.ko.md#클라이언트)입니다.
  클라이언트 동작 케이스는 `tests/WindowsMcpClient.Tests`(net10.0, 스텁 HTTP 서버와
  가짜 인증 소켓으로 클라이언트를 실행하는 블랙박스 테스트)가 고정합니다.
  클라이언트를 바꾸면 이 테스트를 실행하고 케이스를 함께 갱신합니다.
  토큰 없이 로컬 서버에 `list-tools`를 보내면 HTTP 401이 정상적인 인증 경계 확인이며,
  이를 피하려고 config에서 키를 꺼내 쓰지 않습니다.
  인증 포함 전 명령은 임시 config와 더미 키의 테스트 인스턴스로 확인됐고,
  기록과 확인 범위는 [README 클라이언트 절](README.ko.md#클라이언트)에 있습니다.
- 터미널 세션(`Terminal`)이 명령 실행의 기본 경로이며 파이프 전용입니다.
  일회성 `PowerShell` 도구는 세션과 구분되는 예외 경로로, 세션 문제 원인 확인처럼 상태가 필요 없는 경우에만 씁니다.
  interactive 실제 콘솔 모드는 제거됐고, 기본 창은 한 방향 mirror이며 `visible=false`면 창이 없습니다.
  `run`는 OSC 133 완료 신호에서 출력과 함께 돌아오므로 평소 `result`가 필요 없습니다.
  응답을 잃으면 재전송하지 말고 `run` 전 오프셋으로 `result`를 불러 회수합니다.
  서버 재시작으로 세션 버퍼가 사라지면 결과는 알 수 없으며 자동 재실행하지 않습니다.
  같은 세션 `run`는 직렬화되고, 다른 세션과 다른 도구는 병렬 처리됩니다.
  클라이언트 병렬은 한 프로세스 안 동시 요청이며, 결과 파일 옵션은 큰 결과용입니다.
  서브에이전트 병렬 시 세션은 에이전트별로 분리 배정하고, 같은 세션 공유는 순서 보장이 없습니다.
  새 세션을 열기 전에 `list`로 살아 있는 세션을 확인해 재사용합니다. `open` 기본값 `reuse=true`는 같은 이름 또는 같은 셸·cwd·소유자·표시 여부의 세션을 반환하고, 분리 배정은 서로 다른 이름이나 `owner`로 유지합니다.
  mirror 창 제목에는 세션 ID·셸·cwd·소유자가 표시되고, 창은 세션 종료와 함께 닫힙니다.
  강제 종료된 서버가 남긴 고아 mirror 창은 다음 serve 시작 때 자동 정리됩니다.
  긴 대기는 구간 갱신으로 나눕니다.
  VM 백그라운드 명령이 약 607초에 종료된 관측 때문입니다.
  클라이언트 `batch` 안의 긴 `Terminal` `run`/`result` 단계도 구간 갱신과 잘린 출력 자동 조립을 받으며, 순서는 유지됩니다.
  `Batch` `timeout_seconds`나 `max_text` 상한을 명시한 배치는 서버 `Batch` 한 요청 의미를 유지하고 분해하지 않습니다.
  서브에이전트는 작업이 끝나면 자기 세션을 닫아 mirror 창이 남지 않게 하고, 메인·사용자 확인용 세션은 유지합니다.
- `tools/WindowsMcpConfigGui`: config GUI입니다.
- `tests/WindowsMcpCs.Tests`: 외부 패키지 없는 테스트 러너입니다.
- 사용자 문서는 루트 `README.ko.md`가 원본이고 `README.md`가 영어판입니다.
- 생성·주제 문서는 `GenDocs/`에 두고, 문제 해결 문서는 `GenDocs/Agent/troubleshooting/`에 둡니다.
- 문서 목록의 원본은 [README 문서 목록](README.ko.md#문서-목록)이며, 여기에 다시 나열하지 않습니다.
- 문서와 프로젝트 등록은 `WindowsMcpCs.slnx`입니다.
- 새 Markdown 문서는 README 문서 목록과 `WindowsMcpCs.slnx`에 함께 등록합니다.
  솔루션에서는 실제 경로와 같은 폴더(예: `/GenDocs/`)에 둡니다.
  루트 문서만 `/Solution Items/`에 둡니다.
- 도구 설명과 스키마 원본은 `src/WindowsMcpCs/Mcp/tool-definitions.json`입니다.
  도구를 바꾸면 설명에 예시를 포함해 사전 지식 없이 쓸 수 있게 고칩니다.
- 경로는 하드코딩하지 않습니다.
  config 경로, 포트, 해시 등록 위치는 인자나 config에서 가져옵니다.

<!-- h:de0169 -->
## 작업 경계

- 서버는 제한 Windows 계정 `muse`로 실행되는 것을 전제로 합니다.
- 실제 config를 통째로 다시 쓰지 않습니다.
- 바꾸라고 한 키만 바꾸고 나머지 섹션과 키는 그대로 보존합니다.
- auth key 값은 출력하거나 문서에 적지 않습니다.
- 백그라운드 실행 허용 기본값은 `false`입니다.
  CLI·환경변수 우회를 만들지 않습니다.
- 서버 교체와 재시작은 사용자가 합니다.
  실행 중인 서버가 exe를 잠그면 Release 빌드 복사 실패를 컴파일 오류와 구분해 보고합니다.
- push는 사용자가 합니다.
- 실제 config는 제한 계정 `muse`에게 읽기 전용으로 만들지 않습니다.
  config GUI가 `muse` 계정으로 실행돼 config를 저장해야 하므로, 읽기 전용이면 GUI 저장이 막힙니다.
- 해시 등록 위치는 config의 `[hash_id] registry_root`에 설정합니다.
- 데스크톱 제어 해제는 바깥 호출 종료 즉시 자동 해제와 `Ctrl+Alt+Shift+Backspace`만입니다.
  마우스 이동·버튼·휠 입력과 일반 키보드 입력을 사용자 활동으로 기록해 제어권을 풀거나 다음 획득을 막는 경로를 만들지 않습니다.

<!-- h:0eee40 -->
## upstream 커밋 반영 절차

upstream 커밋은 시간순으로 하나씩, 아래 순서를 건너뛰지 않고 처리합니다.
반영은 upstream diff를 검토하고, 승인된 동작을 이 저장소에 C#으로 직접 구현합니다.

1. **코드 검토와 보고**: 커밋 diff를 직접 읽고 필요성, 포크 구조와의 겹침·충돌 위험, 예상 효과를 판단해 보고합니다.
   보안 검토도 이 단계에서 함께 합니다.
   악성 코드, 데이터 유출(네트워크·파일 전송), 임의 실행(셸·프로세스·동적 코드 실행), 권한 확대(인증·ACL·도구 노출 범위 변경), 의존성 변경(새 패키지·설치 스크립트·바이너리)을 확인합니다.
2. **승인**: 보고를 받은 사용자가 승인할 때까지 기다립니다.
   보고와 승인 전에는 cherry-pick을 시도하지 않습니다.
3. **적용**: 승인된 커밋만 하나씩 이 저장소에 같은 동작으로 구현합니다.
  cherry-pick은 하지 않습니다.
4. **테스트와 호환성 확인**: 각 커밋마다 관련 테스트를 실행하고, 포크 기능(인증, `Batch`, `Terminal`, 바이너리 파일 전송과 묶음 전송, 창 캡처, 콘솔 로그, config GUI)이 깨지지 않았는지 확인합니다.
   승인 후 적용이나 검증이 실패하면 그 지점에서 멈추고 보고합니다.
5. **기록**: 적용·건너뜀 여부와 이유, 테스트 결과를 `GenDocs/Agent/upstream-log.ko.md`와 영어판 `upstream-log.md`에 기록합니다.

<!-- h:75505e -->
## 포팅 검증

upstream 반영, 도구·모드 추가, 권한·config 구조 변경 뒤에는 [포팅 검증](GenDocs/Agent/port-verification.ko.md) 절차를 전부 확인합니다.
관련 테스트만 돌리고 통과로 판단하지 않습니다.

<!-- h:dc4aa8 -->
## 검증 체크리스트

커밋 전 확인 항목은 [검증 체크리스트](GenDocs/Agent/verification-checklist.ko.md)를 따릅니다.
항목은 그 문서에만 적고 여기에 중복해 나열하지 않습니다.
