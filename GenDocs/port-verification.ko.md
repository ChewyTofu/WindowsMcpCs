# 포팅 검증

[English](port-verification.md)

> 이 프로젝트는 100% AI가 만들었습니다.

> 대상: 에이전트용 문서입니다.

이 문서는 에이전트의 기억이 없어도 이 C# 교체본의 구조가 깨졌는지 판단할 수 있게 하는 기준입니다.
Python 포크 원본의 동작을 그대로 이어가는 것이 원칙이며, 새로 구현하면서 모드·조건·반환 필드를 지어내지 않습니다.
원본 반영, 도구·모드 추가, 권한·config 구조 변경 뒤에 전부 확인합니다.
하나라도 확인하지 못하면 통과로 보고하지 말고, 확인하지 못한 항목과 이유를 기록합니다.
도구 인자와 호출 방법의 원본은 `tools/list`의 도구 설명과 `inputSchema`입니다.
이 문서는 그 설명을 복사하지 않고, 깨지면 안 되는 동작과 확인 절차만 적습니다.

## 불변 조건

- 모든 도구 호출은 authorization gate를 거칩니다.
  `[authorization]`가 없으면 legacy 동작이며, 있으면 `enabled` 키 없이 항상 켜집니다.
- 모드 있는 도구는 `Tool.mode` leaf 규칙만 씁니다.
  같은 leaf에서는 자식 모드가 부모 모드를 덮고, 없으면 `extends` 체인을 상속합니다.
  상속 체인 어디에도 규칙이 없으면 거부합니다.
- `Default` 모드는 필수이며 삭제·이름 변경할 수 없습니다.
  새 config의 활성 모드는 `Default`를 상속하는 `Development`입니다.
  `Development`는 모든 `FileSystem.*` leaf와 명령 실행(`PowerShell`)을 `allow`로 추가합니다.
  실제 config가 프리셋과 다르면 사용자 의도로 보고 보존하며, 임의로 되돌리지 않습니다.
- 액션은 `allow`, `allow+control`, `ask`, `ask+control`, `deny`뿐입니다.
  `+control`은 `Click`, `Type`, `Scroll`, `Move`, `Shortcut`, `MultiSelect`, `MultiEdit`, `App.resize`, `App.switch`에만 허용됩니다.
- `ask`는 Allow 버튼을 눌러야 실행됩니다.
  승인 창을 닫거나 시간 초과 기본값이면 거부됩니다.
  승인 창이 열려 있는 동안 다른 호출은 `ControlStatus`를 제외하고 즉시 거부됩니다.
  지연 중 승인 창이 열리면 실행 전에 다시 검사합니다.
- 승인 인자 요약과 콘솔 로그에서 비밀값은 가려집니다.
- 잘못된 권한 config는 `ControlStatus`를 제외한 호출을 거부하는 fail-closed입니다.
  권한 변경은 다음 호출 전에 다시 읽고, server·tools·control 변경은 재시작이 필요합니다.
- `ControlStatus`와 `Batch`는 항상 허용되고 규칙으로 설정할 수 없습니다.
  끄려면 `[tools] exclude`에 넣습니다.
  config에 남은 구형 `ControlStatus`·`Batch` 규칙은 서버가 거부하므로, GUI는 로드할 때 경고와 함께 제거하고 저장에 남기지 않습니다.
- `Batch`는 최대 50개 호출을 순서대로 실행합니다.
  각 하위 호출은 따로 보낸 것과 같은 권한·지연·화면 조작권 검사를 거치고, 재귀 `Batch`는 거부됩니다.
  기본값은 첫 실패에서 중단(`skipped`, `stopped_at`)이며, 계속 실행은 `stop_on_error=false`를 명시할 때만 합니다.
  `expect` 문자열·필드 경로·`{contains, fields}` 검사의 불일치는 `EXPECT_MISMATCH`입니다.
  `timeout_seconds`는 승인 대기·지연·화면 조작권 대기를 포함한 묶음 전체를 제한합니다.
  초과 시 종료 가능한 작업(`PowerShell` 프로세스, `Terminal.send` 세션)은 실제로 종료하고 확인한 뒤 보고합니다.
  종료할 수 없는 인프로세스 작업은 `termination`에 `killed=false`, `still_running=true`로 명시합니다.
  열려 있는 승인 창은 시간 제한으로 닫히지 않으며, 그 하위 호출은 실행되지 않습니다.
  텍스트 결과에는 기본 크기 제한이 없고, `max_text_chars_per_call`·`max_total_text_chars`를 준 경우에만 잘리며 `truncated`로 표시됩니다.
  이미지·오디오 페이로드는 `include_binary_payloads=true`를 준 경우에만 데이터까지 포함합니다.
- 명령 실행은 하나의 권한입니다.
  `Terminal.start`와 `Terminal.send`는 별도 규칙 없이 `PowerShell` 규칙을 따릅니다.
  구형 `Terminal.start`/`Terminal.send` 규칙은 `PowerShell` 규칙이 없을 때만 적용되고, GUI에서는 `PowerShell` 규칙으로 합쳐집니다.
  안전 프리셋에서 `Terminal.read`·`Terminal.status`·`Terminal.list`는 `allow`, `Terminal.close`는 `ask`입니다.
- `Terminal` 세션은 `cd`와 환경변수를 다음 호출까지 유지합니다.
  셸을 지정하지 않으면 `[terminal] default_shell`(기본값 `cmd`)을 쓰며, GUI Server 탭에서 바꿀 수 있고 다음 세션부터 재시작 없이 적용됩니다.
  `visible=true` 미러 창은 한 방향입니다.
  창 입력은 세션에 전달되지 않고, 창을 닫아도 세션은 계속되며, `close`가 세션과 미러 창을 함께 종료합니다.
  `window_mode="interactive"`는 셸 자체의 실제 콘솔 창이라 사람이 같은 셸에 명령을 칠 수 있고, 에이전트 명령·출력·에러가 창과 세션 버퍼 양쪽에 뜹니다.
  interactive 창을 닫으면 셸이 끝나고, mirror 창을 닫으면 보기만 멈춥니다.
- `/files` GET은 `FileSystem.read`, PUT은 `FileSystem.write` 권한을 따릅니다.
  overwrite는 명시하지 않으면 거부되고, SHA-256이 맞지 않으면 실패하며, 부모 폴더가 없으면 만들지 않습니다.
  묶음 전송 `POST /files/batch/download`·`POST /files/batch/upload`는 1~200개 파일을 manifest 한 줄 뒤의 바이트로 주고받습니다.
  파일마다 권한 검사를 거치고, 업로드 manifest 경로는 중복될 수 없으며, 전부 검증된 뒤에야 목적 파일을 교체합니다.
- `Screenshot` 창 선택 인자 `window_hwnd`, `window_title`, `process_name`, `pid`, `restore_minimized`가 schema에 남아 있습니다.
  최소화된 창은 명시 없이는 조용히 복원하지 않습니다.
  Win32 핸들은 포인터 크기 타입으로 선언되어 2^31을 넘는 핸들에서도 넘침 오류가 나지 않습니다.
- 콘솔 로그 문장은 영어이며 인자는 `key="value"` 쌍을 ` | `로 구분합니다.
  비밀값은 가려집니다.
  색상은 stderr가 터미널일 때만 켜지고 `NO_COLOR`·`TERM=dumb`이면 꺼지며 `FORCE_COLOR`이면 강제됩니다.
  `Batch`와 `/files` 묶음은 박스 테두리와 묶음 ID·단계 번호로 표시됩니다.
- GUI 권한 탭 그룹은 `GUI control — App`(`App.resize`, `App.switch`만), `GUI control`, `App launch`(`App.launch`, `App.launch_executable`), `Observation`, `Files`, `Binary files`, `Command execution`, `System — Terminal`, `System — Process`, `System — Registry`, `System — Clipboard`, `System — Other`입니다.
  명령 실행은 `PowerShell / Terminal.start/send` 한 행뿐이고, `Batch` 행은 없으며 `ControlStatus` 행은 읽기 전용입니다.
- GUI 저장은 알 수 없는 섹션·키와 auth key를 보존하고, 기존 파일을 백업한 뒤 원자적으로 교체합니다.
  실제 config를 통째로 다시 쓰지 않으며, 바꾸라고 한 키만 바꿉니다.
- 백그라운드 실행은 기본값 `false`입니다.
  사용자에게 보이는 콘솔 창 없이 숨김·분리 실행되면 시작을 거부하고, 허용은 config GUI나 config `[server] allow_background`로만 합니다.
  CLI·환경변수 우회는 없습니다.
- 해시 도구 `HashId`는 별도 모듈(`src/HashId`)이며 GUI에 넣지 않습니다.
  읽기 명령은 권한 설정이 필요 없고, 쓰기 명령은 `HashId.<명령>` 인가 규칙을 따릅니다.
- 새 config 기본값은 `streamable-http`, host `0.0.0.0`(따옴표 없음), 포트 8000, `Registry`·`Process` 제외, idle timeout 0.1초입니다.
  화면 조작권은 바깥 호출이 끝나는 즉시 해제되고, `Batch` 안에서는 단계 사이에 풀리지 않습니다.

## 테스트

저장소 루트에서 테스트 러너와 GUI 셀프테스트를 실행합니다.
실행 중인 서버가 `windows-mcp-cs.exe`를 잠그고 있으면 Release 빌드가 복사 단계에서 실패합니다.
그 경우 컴파일 오류와 구분해 보고하고, 서버를 멈추고 다시 빌드하는 것은 사용자가 합니다.

```cmd
dotnet build WindowsMcpCs.slnx -c Release
dotnet run --project tests\WindowsMcpCs.Tests -c Release
dotnet run --project tools\WindowsMcpConfigGui -c Release -- --self-test
```

Python 원본 쪽 변경을 반영했으면 원본 저장소의 관련 테스트 결과와 대조합니다.
예를 들어 Registry는 원본 `tests/test_registry.py`, Shortcut은 `tests/test_shortcut_keys.py`입니다.

## 라이브 확인

서버를 새 코드로 재시작한 뒤 확인합니다.

- `tools/list`에 의도한 도구만 있고, 제외한 `Registry`·`Process`가 없는지 확인합니다.
  `Batch`와 `Terminal`이 목록에 있는지도 확인합니다.
- `Batch` 순서 실행, 첫 실패 중단, `expect` 불일치 중단, 전체 시간 제한 시 종료 보고를 확인합니다.
- `Terminal` 세션의 `cd`·환경변수 유지, 기본 셸, `visible` 미러 창과 `window_mode="interactive"` 실제 셸 창, `close`를 확인합니다.
- `Screenshot` schema에 창 선택 인자가 있는지 확인합니다.
  가려진 창 캡처와 최소화된 창 오류도 확인합니다.
- `ControlStatus`로 제어 상태와 idle timeout을 확인합니다.
- 실제 config의 transport, host, port, auth key 존재 여부, exclude, active mode를 값 노출 없이 확인합니다.
- 권한 규칙 하나를 바꿔 재시작 없이 다음 호출에 반영되는지 확인하고 원래대로 되돌립니다.
- `ask` 승인 창, `/files` 단일·묶음 업로드·다운로드 해시 일치를 확인합니다.
- 콘솔 로그의 영어 문장, 인자 구분자, 박스, 색상과 `NO_COLOR`를 확인합니다.
- config ACL에서 제한 계정 `muse`가 읽기만 가능한지 확인합니다.
  아직 아니면 완료로 보고하지 않습니다.

## 새 도구·모드 추가

Python 원본이 새 도구나 기존 도구의 새 mode를 추가하면 다음을 함께 갱신합니다.

- authorization leaf 목록과 `+control` 허용 여부
- GUI 도구 표, 그룹, Default 프리셋, Server 탭 도구 체크박스
- 도구 설명·스키마(`src/WindowsMcpCs/Mcp/tool-definitions.json`)와 콘솔 로그 설명
- `README.ko.md`·`README.md`의 기능 소개(이름과 한 줄 목적)와 GUI 문서의 config 모델
  도구 사용법과 인자 설명은 `tools/list`에만 둡니다.
- 테스트와 이 문서

새 도구에 규칙이 없으면 기본 deny입니다.
GUI에 보이지 않거나 문서와 schema가 어긋난 상태로 두지 않습니다.
