<!-- h:05c29e -->
# 검증 체크리스트

[English](verification-checklist.md)

> 이 프로젝트는 100% AI가 만들었습니다.

> 대상: 에이전트용 문서입니다.

이 저장소에서 커밋하기 전에 확인할 항목만 적습니다.
공통 항목은 [muse-local-setup-log 검증 체크리스트](https://github.com/ChewyTofu/muse-local-setup-log/blob/main/GenDocs/Agent/verification-checklist.ko.md)를 따르고, 여기에 복사하지 않습니다.

- [ ] 공통 검증 체크리스트를 확인했습니다.
- [ ] 기능이 바뀌면 `README.ko.md`와 영어판의 기능 소개(이름과 한 줄 목적)를 현재 동작과 맞췄고, 도구 사용법과 인자 설명을 문서에 복사하지 않았습니다.
- [ ] GUI가 바뀌면 GUI 문서와 셀프테스트 설명을 현재 동작과 맞췄습니다.
- [ ] 도구·모드·권한·config 구조가 바뀌면 [포팅 검증](port-verification.ko.md) 절차를 전부 확인했습니다.
- [ ] upstream 커밋을 반영하거나 건너뛰면 [upstream 반영 기록](upstream-log.ko.md)에 여부와 이유를 적었습니다.
- [ ] 도구 의미가 바뀌면 도구 정의와 테스트를 함께 갱신했고, 지어낸 모드·조건·반환 필드가 없습니다.
- [ ] 실제 config의 auth key 값과 비밀값이 문서와 커밋에 없습니다.
- [ ] 새 Markdown 문서는 `README.ko.md`·`README.md` 문서 목록 링크와 `WindowsMcpCs.slnx` 실제 폴더 등록을 함께 추가했습니다.
