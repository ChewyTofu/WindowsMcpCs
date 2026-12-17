# 문제 해결

[English](windows-mcp.md)

> 이 프로젝트는 100% AI가 만들었습니다.

> 대상: 에이전트용 문서입니다.

확인된 문제의 원인과 우회 방법만 적습니다.
검증 절차는 [포팅 검증](../port-verification.ko.md)에 있습니다.

## 창 캡처

같은 제목의 창이 여러 개이면 제목만으로 캡처 대상을 정하지 않습니다.
`Screenshot`의 `window_hwnd`와 `pid`를 함께 지정합니다.
최소화된 창은 `restore_minimized`를 명시하지 않으면 조용히 복원하지 않고 오류를 냅니다.

2026-12-18에 고쳐진 문제: `Screenshot`에 `pid`를 정수로 줘도 `pid must be an integer` 오류가 났고, `window_hwnd`를 정수로 줘도 같은 오류가 났습니다.
원인은 C# `int`로 만들어진 JSON 값이 `long` 변환에 답하지 않는 것이었고, `window_hwnd`가 Int32 범위를 넘으면 검증 단계에서도 거부됐습니다.
지금은 `window_hwnd`를 `IntPtr`로, `pid`를 `int`로 읽고, Int32 범위를 넘는 핸들도 받습니다.
서버를 재시작하기 전에는 실행 중인 서버에 이 수정이 적용되지 않습니다.

## 서버가 시작되지 않음

포트 8000이 이미 사용 중이면 `Failed to bind to address http://[::]:8000: address already in use` 오류로 시작이 거부됩니다.
같은 포트로 서버 두 개를 띄울 수는 없습니다.
기존 서버를 멈춘 뒤 다시 켭니다.

보이는 콘솔 창 없이 숨김·분리 실행하면 백그라운드 실행 거부 오류로 시작이 거부됩니다.
기본값이 `allow_background = false`이기 때문입니다.
백그라운드로 돌리려면 config GUI Server 탭에서 Background run을 켜서 저장한 뒤 다시 시작합니다.

## Release 빌드 복사 실패

서버가 실행 중이면 `windows-mcp-cs.exe`가 잠겨 Release 빌드가 복사 단계(MSB3026)에서 실패합니다.
컴파일 오류가 아닙니다.
서버를 멈추고 다시 빌드합니다.
서버 교체와 재시작은 사용자가 합니다.
