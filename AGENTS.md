# 마실 백엔드

공중화장실 찾기 서비스의 API 와 Worker. .NET 10, EF Core, PostGIS, Azure Container Apps.

함께 보는 저장소: 웹 `Mashil-Front` (로컬 `Mashil-web`), 앱 `Mashil-App` (요구사항과 설계 문서도 여기 `docs/`)

## 작업 규칙

- 답변, PR 제목과 본문: 한국어. 커밋 메시지: 영어 `영역: 요약`
- 커밋, push, PR: 사용자가 요청했을 때만. main 에 직접 커밋하지 않고 `origin/main` 에서 새 브랜치
- PR 병합, 운영 배포, 운영 데이터 변경: 그 건에 대한 사용자 승인 필요. 지난번 승인은 이번 승인이 아님
- 동작을 바꾸는 작업: 실패하는 테스트 먼저 → 최소 구현 → 정리. 테스트 이름은 동작을 설명
- 통과시키려고 기대값을 고치거나 테스트를 지우지 않기. 기대가 낡았으면 이유를 PR 에 적기
- 보고: 확인한 것과 확인하지 못한 것을 나눠 적기
- 공개 저장소. 키, 토큰, 비밀번호, 개인 이메일, 리소스 ID 를 커밋하지 않기

## 구조

- `src/Mashil.Api`: HTTP API. 배포 이미지에 웹 빌드도 포함
- `src/Mashil.Worker`: 매일 04:30 KST 공공데이터 갱신, 지오코딩
- `src/Mashil.Import`: 가져오기와 정규화. `src/Mashil.Infrastructure`: DB 와 마이그레이션
- 로컬 실행 방법: `README.md`

## 검사

```bash
dotnet test tests/Mashil.Import.Tests
dotnet test tests/Mashil.Api.Tests
# DB 가 필요한 테스트. MASHIL_TEST_DB 가 없으면 조용히 건너뜀 (README 의 "테스트" 참고)
dotnet test tests/Mashil.Import.IntegrationTests --filter "FullyQualifiedName~이름"
```

- 통합 테스트는 로컬에서 매우 느림. 관련된 것만 돌리고 전체는 CI 에서 확인
- 시각에 따라 달라지는 동작은 `TimeProvider` 로 시험. 경계 양쪽 모두
- 개방 상태 판정과 추천 점수는 웹에도 따로 구현. 한쪽을 바꾸면 다른 쪽도 같이

## 배포

자세한 절차: `docs/RELEASE.md`, `docs/AZURE.md`

1. 백엔드나 웹 main 에 병합 → 개발 서버(toilets-dev.ironhiro.dev)에 자동 배포
2. 개발 서버 확인: `/healthz/version`, `/version.json`, `/healthz/ready`
3. 사용자 승인 뒤 `bash tools/release.sh --dry` → `bash tools/release.sh`
4. 운영(toilets.ironhiro.dev)에서 같은 주소로 확인

- 운영은 개발 서버에 떠 있는 이미지를 그대로 승격. **그때 개발에 올라간 웹 변경도 함께 나감** → 승인받을 때 웹 변경도 알리기
- 스키마 변경은 직전 서버와도 호환되게 (expand/contract)
- 개발 Worker 는 비용 때문에 평소 꺼 둠. 켠 채로 두지 않기. 그래서 개발 서버의 화장실 데이터는 운영보다 오래됨

## 일일 갱신

- 결과는 Discord 알림, 관리자 화면 "임포트와 재정규화", Worker 로그의 `run #` 줄에서 확인
- 운영 DB 는 로컬에서 접속 불가. Worker 로그는 Log Analytics 의 `ContainerAppConsoleLogs_CL` 테이블
  - Windows 에서는 `az rest ... --output-file 파일` 로 받기 (화면 출력은 한글이 깨짐)
- 운영과 개발의 공개 데이터 비교: `/api/toilets/snapshot`

## 정해진 것

- 화장실 목록은 공식 데이터(LOCALDATA)를 따름. 원본에서 빠진 곳을 임의로 되살리지 않음 (2026-12-17)
- 원본에서 3회 연속 빠지면 삭제. 관리자가 상태를 정한 곳은 자동 처리에서 제외
- 값이 아닌 관리용 컬럼만 바뀐 행은 "메타만"으로 따로 세고 알리지 않음
