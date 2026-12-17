# AGENTS

[English](AGENTS.md)

> 대상: 에이전트용 문서입니다.
> 이 프로젝트는 100% AI가 만들었습니다.

## 공통 규칙

작업 전에 muse-local-setup-log의 `AGENTS.ko.md`,
`GenDocs/work-rules.ko.md`, 이 문서를 실제로 읽어라.
공통 문서 규칙과 작업 규칙은 그쪽이 원본이다.

## 이 저장소

- `src/WindowsMcpCs`: MCP 서버 본체. `Mcp/`(디스패처·Batch·도구 정의),
  `Tools/`(도구 구현), `Authorization/`(config·인가), `Desktop/`(Win32·
  스크린샷·UIA), `Files/`(/files 전송)로 모듈과 폴더를 나눈다.
- `src/HashId`: 해시 도구 모듈. 서버와 코드가 섞이지 않게 별도
  프로젝트로 유지하고, GUI에 넣지 않는다.
- `tools/WindowsMcpConfigGui`: config GUI. 해시 도구는 넣지 않는다.
- `tests/WindowsMcpCs.Tests`: 외부 패키지 없는 테스트 러너.
- 도구 설명과 스키마 원본은 `src/WindowsMcpCs/Mcp/tool-definitions.json`
  이며, 기존 Python 서버의 tools/list에서 가져왔다. 도구를 바꾸면
  설명에 예시를 포함해 사전 지식 없이 쓸 수 있게 고쳐라.
- 경로는 하드코딩하지 않는다. config 경로, 포트, 해시 등록 위치는
  인자나 config에서 가져온다.
- 기존 Python Windows-MCP 저장소는 유지·보수 대상이며, 이 저장소가
  교체본이다. 서버 교체와 재시작은 사용자가 한다.
- push는 사용자가 한다.
- 도구 의미의 원본은 Python 포크의 `src/windows_mcp/tools/`이다.
  새로 구현하면서 모드·조건·반환 필드를 지어내지 말고 원본과 대조해라.
  (예: Terminal `name` = `session_id`, WaitFor 조건 다섯 개)
