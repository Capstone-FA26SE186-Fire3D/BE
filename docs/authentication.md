# Xác thực và tài khoản BE

Personal phone policy bổ sung07/10/2026: canonical phone unique giữa mọi user (kể cả inactive/deleted), NULL tùy chọn; không unique chéo organizations. Register email/Google và PATCH cá nhân map đúng index thành409 `PHONE_NUMBER_EXISTS`/`errors.phoneNumber`, giữ proof khi conflict. [Contract, migration và test tay](personal-phone-uniqueness.md).

## Chuẩn sản phẩm

Đọc [FR-AUTH](../../Docs/fire_evacuation_requirements.md), [workflow đăng ký/profile](../../Docs/fire-evacuation-training-workflows.md) và [technology contract](../../Docs/fire-evacuation-training-technology.md). Chuẩn hiện hành là:

Đối chiếu ngày 04/10/2026 tại BE `e42a2eb`: [v7 contract](../../Docs/schema_v7_contract.md) biểu diễn OTP challenge/proof, reset email jobs và installation bền vững. Tên bảng đích không chứng minh EF mapping/grants đã khớp; xem DB-01 trong checklist.

- BE quản lý email/password local, password hash và Fire3D session. Supabase chỉ là PostgreSQL; không dùng Supabase Auth.
- Firebase xác minh Google identity. Firebase không cấp role nghiệp vụ. Role, trạng thái và tenant lấy từ PostgreSQL.
- Trainee đăng ký local với email, username, password và confirm password. OrganizationUser đăng ký với email/password và hồ sơ organization; username cá nhân tùy chọn. Client không tự chọn role/tenant.
- Google identity mới phải qua onboarding ngắn hạn và chọn Trainee hoặc OrganizationUser. Identity đã liên kết đăng nhập theo role/tenant hiện có. Không tự nối tài khoản chỉ vì email trùng.
- Trainee username lowercase, duy nhất toàn hệ thống và hoàn tất lúc đăng ký/onboarding; không yêu cầu username ở game start.
- Forgot/Reset Password là một luồng: email chứa mã OTP 6 số (Redis, 10 phút, sai 5 lần khóa), nhập mã cùng mật khẩu mới. Change Password là luồng trong phiên đăng nhập, xác minh mật khẩu hiện tại rồi nhận mật khẩu mới. Cả hai thu hồi các refresh session theo contract; chỉ reset gửi Mailgun.
- Google UID nullable/unique khi liên kết. Link Google vào tài khoản local cần chứng minh đã xác thực tài khoản local; không tự động link.

## Hiện trạng source BE trên nhánh triển khai (không suy ra deployment/main)

Cập nhật luồng ngày **03/10/2026**, đối chiếu controller, handler và store trong checkout. Bằng chứng HTTP Azure và phần provider chưa nghiệm thu nằm tại [payos-deployment.md](payos-deployment.md); tài liệu flow không chứng minh email/Google production đã hoạt động.

### Luồng form trước, OTP trước khi tạo identity

FE nhập form và giữ trong bộ nhớ, chuyển sang màn hình OTP. `request-otp` nhận email; `resend-verification` gửi lại OTP sau cooldown. Email đã có account trả **409 EMAIL_EXISTS + errors.email**, kể cả khác casing hoặc account bị khóa/xóa mềm; không enqueue email. Email mới trả 202, chưa có identity. Đây là quyết định thông báo email trùng cho form; forgot-password vẫn che account existence bằng 202.

Nút “Xác thực và đăng ký” gọi verify-otp rồi, khi nhận proof, gửi toàn bộ JSON form + registrationToken tới register/trainee hoặc register/organization. Verify không kiểm mật khẩu và chưa tạo account. Validation cuối cùng chạy ở register; consume proof, identity/organization và audit atomic. Form sai không làm mất proof; proof đã dùng không tạo account thứ hai. 201 trả account, phải login để lấy JWT.

Password chỉ giữ trong bộ nhớ FE. Đổi email bỏ proof và xác minh lại; reload mất form quay lại form. Không lưu password vào URL hay web storage. `/check-email/` chỉ là demo OTP/proof, không đại diện cho form FE hoàn chỉnh. [Kịch bản Swagger và JSON đầy đủ](registration-payos-manual-test.md).

Migration additive `20261003030000_AddNormalizedRegistrationEmail` thêm unique expression index `lower(btrim(email))`, giữ index/cột/data cũ. Nếu legacy có duplicate chuẩn hóa, migration dừng để review; không tự merge/xóa account. Chỉ mapping các constraint email/username/slug đã biết; vi phạm unique không liên quan không giả thành EMAIL_EXISTS.

```mermaid
sequenceDiagram
    participant FE
    participant BE
    participant DB as PostgreSQL
    participant Redis as Redis OTP state
    participant Worker as Email worker
    FE->>FE: Nhập form Trainee hoặc OrganizationUser, giữ trong bộ nhớ
    FE->>BE: request-otp(email)
    BE->>DB: Kiểm email trùng, cooldown/quota; lưu challenge và job
    BE->>Redis: Lưu HMAC OTP + số lần sai + TTL cố định trước commit DB
    BE-->>FE: 202 nếu email mới; 409 nếu email đã có
    Worker->>DB: Claim challenge còn hiệu lực
    Worker->>Redis: Kiểm OTP còn tồn tại, chưa khóa
    Worker->>Worker: Gửi OTP qua Mailgun
    FE->>BE: verify-otp(email, otp)
    BE->>Redis: So khớp HMAC và đếm sai atomic
    BE->>DB: Commit proof; Redis receipt hỗ trợ replay cùng proof
    BE-->>FE: registrationToken và expiresAt, chưa tạo account
    FE->>BE: register/trainee hoặc register/organization (toàn bộ form + proof)
    BE->>DB: Validate; consume proof, tạo identity/organization và audit atomic
    BE-->>FE: 201 AccountResponse
    FE->>BE: login(email, password)
    BE-->>FE: 200 accessToken, refreshToken, user
```

Quy tắc FE/BE cho cả hai loại account:

- [OTP Redis](otp-redis.md): OTP hash, hạn dùng và số lần sai lưu ở Redis; DB giữ metadata, proof và job email mã hóa. Redis lỗi trả `503 OTP_STORE_UNAVAILABLE`; readiness báo `checks.otpRedis`. Áp dụng cả đăng ký và xác minh đăng nhập lần đầu; cần cắt chuyển có kiểm soát theo migration mới.

- `request-otp` và `resend-verification` cùng gọi `RequestRegistrationOtpCommand`/`RegistrationOtpStore`. Trong 60 giây trả202 nhưng không tạo job mới; sau cooldown tạo mã mới, vô hiệu challenge/proof cũ. Quota 5/email/giờ, 20/IP/giờ; vượt quota429 OTP_RATE_LIMITED cùng Retry-After. 202 không chứng minh email đã delivered.
- OTP là chuỗi sáu số, giữ số 0 đầu, hạn 10 phút. Verify sai đủ 5 lần vô hiệu challenge. Proof hạn 15 phút, gắn email và dùng một lần trong transaction register; proof không phải access token.
- Trainee gửi email/username/password/confirmPassword; username chuẩn hóa lowercase, 3–30 ký tự `a-z`, số, `.`, `_`, `-`. OrganizationUser gửi email/password/confirmPassword và organizationName/address/phone; route hiện tại không nhận username cá nhân. Các field fullName/dob/gender/phoneNumber theo DTO từng route.
- Password mới 6–128 ký tự, không chỉ khoảng trắng, không tự trim; confirmPassword khớp chính xác. DOB `YYYY-MM-DD`, không tương lai; phone chuẩn hóa 6–15 chữ số, có thể có dấu`+` đầu. JSON enum gửi tên.
- Register thiếu/sai/hết hạn/đã dùng proof trả400 EMAIL_VERIFICATION_REQUIRED; email/username trùng409. Validation form sai chưa consume proof. Organization và owner được tạo hoặc rollback cùng nhau; client không chọn role, organizationId hoặc gia nhập tenant có sẵn.

- Organization phone conflict: khi index `organizations_phone_normalized_key` đã được triển khai, email registration và Google completion trả409 `ORGANIZATION_PHONE_EXISTS` với `errors.organizationPhoneNumber`; organization PATCH trả cùng code với `errors.phoneNumber`. Chỉ map đúng SQLSTATE23505/tên index này. Conflict rollback proof/account/organization/session/audit; sửa số rồi retry bằng proof còn hạn. Phone của inactive/soft-deleted vẫn được giữ; không áp uniqueness cho phone cá nhân, không suy `0…` tương đương `+84…`. Mapping source không chứng minh index đã được áp lên deployment.
- Migration additive `20261006110000_AddOrganizationPhoneUniqueness` bảo vệ cột `organizations.phone`, không thêm cột hay đổi giá trị/revision legacy. Chạy [preflight chỉ đọc](../database/006_organization_phone_preflight.sql) bằng migration identity thấy toàn bộ tổ chức; kết quả chỉ có ID/lifecycle/số che/loại lỗi. Có duplicate canonical hoặc phone sai định dạng phải xử lý theo quy trình dữ liệu trước, không tự chọn tổ chức thắng. Migration dùng cùng preflight, khóa ghi bảng trong transaction rồi tạo unique expression index; lỗi rollback toàn bộ. Nhiều NULL vẫn hợp lệ, không mở thêm quyền đọc cho API.
- Account mới có emailVerifiedAt dạng timestamp và registrationExpiresAt=null. Registration trả account, không cấp JWT; cần login riêng. Không cần job xóa user chưa verify cho luồng OTP mới vì trước register chưa có user. `/verify-email` chỉ hỗ trợ link pending legacy; forgot-password là luồng reset riêng.

Nguồn: [AuthController](../Fire3D/Fire3D.API/Controllers/AuthController.cs), [SelfRegistrationCommands](../Fire3D/Fire3D.Application/Authentication/Commands/SelfRegistration/SelfRegistrationCommands.cs), [RegistrationOtpStore](../Fire3D/Fire3D.Infrastructure/Authentication/RegistrationOtpStore.cs), [RegistrationOtpEmailWorker](../Fire3D/Fire3D.Infrastructure/Workers/RegistrationOtpEmailWorker.cs).

### Luồng đăng nhập, phiên và đăng xuất

1. FE gọi `POST /api/auth/login` bằng email/password. BE chuẩn hóa email, tìm account và kiểm password/rehash trước khi mở transaction. Sau khi lấy khóa lifecycle rồi user, BE đọc lại identity, kiểm email/hash không đổi và account/organization đang hoạt động cùng điều kiện pending legacy. Session, cập nhật login và audit được ghi atomic với reset fence. Login không áp minimum6 của password mới, chỉ yêu cầu không rỗng/tối đa128 để tương thích tài khoản cũ. Xem [đo và tối ưu authentication](auth-performance.md).
2. Password sai/email không có trả401 INVALID_CREDENTIALS; account/organization bị khóa 403 ACCOUNT_DISABLED. Account pending legacy chưa xác thực/hết hạn trả403 EMAIL_NOT_VERIFIED/REGISTRATION_EXPIRED. Account OTP mới đã verified tại register. Tài khoản Chuyên viên PCCC do quản trị tạo, chưa xác minh email: password đúng trả 403 FIRST_LOGIN_VERIFICATION_REQUIRED kèm challenge, chưa có phiên (mục kế tiếp).
3. Login thành công tạo session family mới, lưu hash refresh token, cập nhật lastLoginAt và audit cùng transaction. Response200 gồm accessToken/refreshToken/user; LoginResponse và TokenResponse không có field expiresAt. TTL do cấu hình Jwt quyết định; mặc định code15 phút access và7 ngày refresh.
4. FE gửi Bearer vào API bảo vệ. Middleware kiểm chữ ký/issuer/audience/expiry rồi đọc DB để kiểm account, organization, role/tenant và family. Access JWT chưa tới exp vẫn bị từ chối sau khi family bị revoke.
5. `POST /api/auth/refresh` nhận refreshToken mới nhất, không cần Bearer. Rotation consume token cũ, cấp cặp mới trong cùng family, giữ hạn tuyệt đối ban đầu. Replay token đã consume/revoke thu hồi family và trả401 INVALID_REFRESH_TOKEN. FE cần đồng bộ refresh, thay cả hai token sau200; policy 10/IP/phút trên mỗi instance trả 429 AUTH_REFRESH_RATE_LIMITED/Retry-After khi vượt quota.
6. `POST /api/auth/logout` dùng Bearer, không body, revoke family hiện tại và trả204. `POST /api/auth/logout-all` kiểm lại family dưới khóa, revoke tất cả family, tắt push bindings và ghi audit atomic, trả204. FE xóa token local; access/refresh cũ bị từ chối. Login mới sau commit tạo family mới; đăng ký device lại nếu cần nhận push.

`GET /api/auth/me` đọc hồ sơ và ETag; mutation profile/Avatar yêu cầu If-Match. Đăng ký device cần UUID installation và X-Installation-Key ngoài Bearer, không đồng nghĩa với việc login cấp phiên thành công.

### Lần đăng nhập đầu của tài khoản do quản trị tạo (BE#235, migration `20261126090000_FirstLoginVerification`)

Phạm vi: tài khoản **FireSafetyExpert** do PlatformAdmin tạo qua `POST /api/accounts`. Vai trò khác do quản trị tạo (Trainee, OrganizationUser, PlatformAdmin) và mọi tài khoản đã có trước migration không đổi (`first_login_step` để trống). Quản trị vẫn đặt mật khẩu ban đầu và tự đưa cho chuyên viên qua kênh riêng.

Trạng thái `users.first_login_step` (cũng có trong `user.firstLoginStep` của login, `/api/auth/me` và danh sách tài khoản của quản trị):

| Giá trị | Nghĩa |
|---|---|
| `VerifyEmail` | Mới tạo. Chưa có phiên nào; quên mật khẩu không gửi link (người giữ hộp thư bị gõ sai không chiếm được tài khoản). |
| `ChangePassword` | Đã xác minh email (`emailVerifiedAt` có giá trị). Phiên chỉ được `POST /api/auth/change-password`, `GET /api/auth/me`, `POST /api/auth/refresh` (BE#245), `POST /api/auth/logout`, `/logout-all`; route `/api` khác trả 403 `PASSWORD_CHANGE_REQUIRED`. |
| `null` | Bình thường. |

Luồng:

1. `POST /api/auth/login` với mật khẩu ban đầu đúng → **403 `FIRST_LOGIN_VERIFICATION_REQUIRED`**, problem có thêm `challengeToken`, `challengeExpiresAt` (30 phút), `codeExpiresAt` (10 phút), `emailHint` (`a***@example.com`) và `resendAfterSeconds`. BE gửi mã 6 số tới email của tài khoản (bảng `first_login_email_jobs`, worker `FirstLoginEmailWorker`, cùng Mailgun với OTP đăng ký). Đăng nhập lại trong lúc mã còn hạn không gửi email mới, chỉ cấp challenge token mới (token cũ hết dùng được).
2. `POST /api/auth/first-login/verify` `{challengeToken, code}` → **200** như login (`accessToken`, `refreshToken`, `user.firstLoginStep: "ChangePassword"`). Lỗi: 400 `FIRST_LOGIN_CODE_INVALID` (`attemptsRemaining`), 400 `FIRST_LOGIN_CODE_EXPIRED`, 400 `FIRST_LOGIN_CODE_LOCKED` sau 5 lần sai (`resendAfterSeconds`, phải gửi mã mới), 401 `FIRST_LOGIN_CHALLENGE_INVALID` (challenge hết hạn hoặc đã bị thay: đăng nhập lại).
3. Thay cho mã: `POST /api/auth/first-login/google` `{challengeToken, idToken}`. Google phải xác minh đúng email của tài khoản (403 `GOOGLE_EMAIL_MISMATCH`); tài khoản chưa liên kết Google thì được liên kết với danh tính đó (409 `GOOGLE_ACCOUNT_IN_USE` nếu Google đó thuộc tài khoản khác). Vẫn phải qua bước mật khẩu trước: chỉ Google (chỉ hộp thư) không đủ, vì quản trị gõ sai email thì người lạ cũng có Google của email đó.
4. `POST /api/auth/first-login/resend` `{challengeToken}` → 202 với challenge (giữ nguyên token); mã mới thay mã cũ và đặt lại số lần sai. Tối đa 1 mã/phút và 5 mã/giờ mỗi tài khoản: 429 `OTP_RATE_LIMITED` + `Retry-After`. Giới hạn này cũng áp cho lần login cần gửi mã mới.
5. `POST /api/auth/change-password` (mật khẩu ban đầu → mật khẩu mới) xóa bước, thu hồi mọi phiên; đăng nhập lại là đăng nhập bình thường.

Mã và challenge token chỉ lưu dạng băm (HMAC-SHA256 / SHA-256); job email giữ mã mã hóa AES-GCM và chỉ gửi khi mã còn là mã hiện tại của tài khoản. Quản trị gõ sai email: `PATCH /api/accounts/{id}/email` (xem [administration](administration.md)); mã đang chờ của email cũ bị hủy.

Nguồn: [FirstLoginVerification](../Fire3D/Fire3D.Application/Authentication/FirstLoginVerification.cs), [FirstLoginVerificationStore](../Fire3D/Fire3D.Infrastructure/Authentication/FirstLoginVerificationStore.cs), [PasswordChangeGuard](../Fire3D/Fire3D.API/Authorization/PasswordChangeGuard.cs), [FirstLoginVerification.sql](../Fire3D/Fire3D.Infrastructure/Persistence/Sql/FirstLoginVerification.sql).

Nguồn: [LoginWithPasswordCommand](../Fire3D/Fire3D.Application/Authentication/Commands/LoginWithPassword/LoginWithPasswordCommand.cs), [RefreshTokenCommandHandler](../Fire3D/Fire3D.Application/Authentication/Commands/RefreshToken/RefreshTokenCommandHandler.cs), [ValidateSessionQueryHandler](../Fire3D/Fire3D.Application/Authentication/Queries/ValidateSession/ValidateSessionQueryHandler.cs), [LogoutAllCommand](../Fire3D/Fire3D.Application/Authentication/Commands/Logout/LogoutAllCommand.cs), [AuthenticationExtensions](../Fire3D/Fire3D.API/Extensions/AuthenticationExtensions.cs).

## Profile/Avatar và contract Swagger

[Checklist toàn bộ endpoint auth](auth-api-checklist.md) phân biệt source/test và provider/deployment. OpenAPI dùng metadata authorization, server tương đối `/`; schema transformer mô tả converter-backed PATCH và proof/enum, operation transformer hiển thị multipart `file` cùng header bắt buộc. `/api/organizations/me` yêu cầu OrganizationUser ở metadata và vẫn kiểm actor/tenant/lifecycle trong handler.

Personal PATCH: omitted giữ nguyên; null xóa DOB/gender/phone, null fullName/username giữ nguyên. Organization PATCH: omitted giữ nguyên, supplied null/rỗng bị từ chối. If-Match lấy từ GET đúng profile; missing428, malformed400, stale412. Avatar candidate được ghi trước copy, lease kiểm theo clock DB sau khóa, finalize/delete/audit/cleanup atomic; test recovery không chứng minh AWS production. [Test Swagger và signed URL không cần API Bearer](avatar-manual-test.md).

### Google: exchange, onboarding và explicit link

Exchange dùng Firebase Admin SDK với `checkRevoked=true`, bắt buộc `email_verified` dạng boolean true và provider `google.com`. Token invalid/expired/revoked hoặc sai provider trả401 INVALID_FIREBASE_TOKEN. Timeout 15 giây và lỗi tạm thời trả503 GOOGLE_PROVIDER_UNAVAILABLE, khác lỗi token; cancellation từ request không bị đổi thành401/503. Sau khóa lifecycle/user, kiểm lại đúng user sở hữu UID và trạng thái account/organization/pending legacy rồi mới cấp family. Mock/HTTP kiểm contract và mapping lỗi SDK; chưa gọi Firebase thật trong đợt này.

FE gửi Firebase ID token dưới dạng JSON string tới `POST /api/auth/login-firebase`. UID đã link trả200 `Authenticated` kèm token BE; email local trùng nhưng UID chưa link trả409 `ACCOUNT_LINK_REQUIRED`. UID/email mới trả200 `OnboardingRequired` kèm `onboarding: {token, expiresAt, email, displayName}` (15 phút), giữ root onboardingToken/expiresAt làm alias deprecated, chưa tạo user/session. `POST /api/auth/google/onboarding/complete` chọn Trainee (username bắt buộc) hoặc OrganizationUser (tổ chức mới + owner atomic). Lưu proof hash, UID/email, displayName nullable và receipt input hash/user ID; tài khoản Google-only không có password. Complete lần đầu trả201 `{status:Authenticated, authentication:TokenResponse}` sau transaction account/organization/receipt/login/refresh-hash/Create+Login audit. Cùng input chuẩn hóa trong24 giờ trả409 ONBOARDING_ALREADY_COMPLETED, không cấp thêm token; khác input409 IDEMPOTENCY_KEY_CONFLICT. Mất response hoặc AlreadyCompleted: FE exchange Firebase token hợp lệ để phục hồi phiên. AccountType canonical trainee/organization, nhận alias Trainee/OrganizationUser, không số enum. FullName bỏ qua dùng tên Google đã lưu. Invalid/expired proof trả400 ONBOARDING_TOKEN_INVALID/ONBOARDING_TOKEN_EXPIRED; validation không consume. Quota10/UID/15m trả429 GOOGLE_ONBOARDING_RATE_LIMITED cùng Retry-After; chờ khóa quá3 giây trả503 ONBOARDING_RETRY_REQUIRED/Retry-After:1. `POST /api/me/link-google` yêu cầu Bearer live + currentPassword + Firebase idToken Google, giữ email/role/tenant, từ chối UID của account khác hoặc replacement. Link mới tăng revision, revoke session/reset proof và audit atomic; trả requiresLogin=true. Replay cùng UID với phiên mới không ghi audit/revoke trùng. Google email có thể khác email local vì có proof của cả hai identity; không đổi email canonical. Pending reset chặn link mới. Google-only thêm password local đầu tiên bằng `POST /api/me/password` với idToken của lần đăng nhập Google trong 5 phút (đúng UID đã link) + newPassword; thành công 204, thu hồi mọi phiên/reset proof và audit atomic; đã có password trả 409 PASSWORD_ALREADY_SET. Hướng dẫn và giới hạn migration/provider: [google-auth-manual-test.md](google-auth-manual-test.md).

Nguồn: [ExchangeFirebaseTokenCommand](../Fire3D/Fire3D.Application/Authentication/Commands/FirebaseLogin/ExchangeFirebaseTokenCommand.cs).

| Năng lực | Source hiện có | Khác biệt so với contract đích |
|---|---|---|
| Local registration | Hai route Trainee/OrganizationUser dùng cùng flow form → OTP → proof → register → login; alias `/register` dùng contract Trainee. | FE form/Google integration chưa kiểm chứng |
| Email verification | OTP registration worker có challenge 10 phút, resend 1 phút, 5 email/giờ, 20 IP/giờ và proof 15 phút dùng một lần. `POST /api/auth/registration/request-otp` gửi OTP lần đầu; `POST /api/auth/resend-verification` gửi OTP mới và vô hiệu mã/proof cũ; `/check-email/` dùng hai route này. `/verify-email` vẫn deprecated cho link của account pending legacy. | Provider Mailgun production vẫn cần nghiệm thu riêng. |
| Local login/session | Login, refresh rotation/replay revoke, logout, logout-all và `/api/auth/me` dùng session family trong DB | Provider/deployment và client cần nghiệm thu riêng; không xóa family để bỏ validation |
| Google | `POST /api/auth/login-firebase`; UID đã liên kết trả `Authenticated`, email local trùng trả `ACCOUNT_LINK_REQUIRED`, Google mới trả `OnboardingRequired` và không tự tạo tài khoản | Onboarding completion/link có source/HTTP/PostgreSQL regression; Firebase/client/deployment chưa kiểm chứng |
| Profile | GET/PATCH cá nhân có ETag; PATCH sửa fullName/username/dob/gender/phoneNumber. GET/PATCH organization đã có cho OrganizationUser, ETag riêng. Avatar có decoder, candidate trước copy và cleanup/recovery worker. | Không coi schema Swagger trống là route thiếu; còn cần kiểm chứng provider/deployment và recovery đúng môi trường |
| Reset password | Forgot tạo job bền vững; worker gửi Mailgun; reset kiểm mã OTP trên Redis, tiêu thụ lần phát hành, đổi hash, thu hồi phiên và ghi audit trong user transaction | Core local reset đã có code; cần đối chiếu bảng token với schema target và kiểm thử rollback/race. Chưa khẳng định Mailgun production đã gửi thật |
| Change password | `POST /api/auth/change-password` kiểm lại live family từ JWT/account/organization dưới khóa, kiểm password, invalidate reset local/legacy qua gate và revoke/audit atomic | PostgreSQL restricted-role/race/rollback có regression; migration/deployment cần nghiệm thu riêng |

Chi tiết request/response hiện tại nằm ở [API guide](api-docs.md). Chi tiết worker/token/cấu hình nằm ở [password-reset.md](password-reset.md). Không copy contract endpoint mục tiêu thành route “đang có” nếu controller chưa triển khai.

## Hướng triển khai khi sửa auth

1. Nghiệm thu Google onboarding/link trên Firebase thật và client; giữ proof/local confirmation, receipt replay và role/tenant theo contract đã triển khai.
2. Kiểm chứng organization profile/Avatar recovery và sửa OpenAPI đang thiếu schema PATCH, multipart/header; các route, decoder và cleanup đã có source. Không nhận URL/avatar data tùy ý từ client.
3. Giữ reset và change thành hai use case riêng nhưng dùng cùng chính sách transaction, token/session revoke và audit của Docs. Core transaction hiện có; đối chiếu mapping schema token và kiểm thử PostgreSQL trước khi coi luồng hoàn tất. Không dùng Firebase password reset cho local password.

## Quy tắc bảo mật

Registration and profile validation return ProblemDetails 400 with a stable `code` of `VALIDATION_ERROR`, an `errors` map keyed by request field, and a `traceId`. Passwords, tokens, credentials and raw provider errors are never included in validation responses or logs.

- Không lưu/trả password plaintext, password hash, reset token thô, Firebase Admin credential, access/refresh token trong log.
- Không nhận role, organizationId, trạng thái hoặc actor tin cậy từ request của client.
- Tài khoản, organization và session phải được xác minh ở BE; mọi truy vấn nghiệp vụ áp dụng role và tenant scope ở server.
- Khi login/password reset chạy đồng thời, bảo đảm khóa user/transaction tránh cấp phiên từ mật khẩu cũ sau reset commit.
- Không tuyên bố xác minh Google, gửi Mailgun, revoke token, migration hoặc quyền DB production đạt nếu chỉ mới có unit/mock test.

## Kiểm tra

Chạy auth test phù hợp theo [integration-tests.md](integration-tests.md). Bao gồm ít nhất: đăng ký role đúng và email/username collision; Google UID mới/đã liên kết/trùng email/race; onboarding retry; profile ETag; mã reset sai/hết hạn/dùng lại/khóa sau 5 lần; change sai mật khẩu cũ; revoke session và rollback khi audit/DB lỗi. Tách test local PostgreSQL khỏi provider test thật.
