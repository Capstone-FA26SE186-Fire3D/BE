# Checklist endpoint auth hiện tại

Nguồn sản phẩm: FR-AUTH-01,04–13 và workflow §2 trong Docs. Nguồn thực thi: `AuthController`, `GoogleOnboardingController`, `GoogleLinkController`, `GooglePasswordController`, `AvatarController`, `OrganizationProfileController`, DI trong Program/AuthenticationExtensions. Phạm vi bảng là identity/auth/profile/Avatar, không gồm API quản trị tài khoản hoặc analytics tổ chức.

✅ = có đường thực thi source, không đồng nghĩa provider/deployment/FE hoàn tất. Các test đọc metadata và HTTP dùng PostgreSQL disposable, Firebase/S3/mail giả lập; giới hạn từng nhóm ở dưới. Có **32 cặp method–route** trong phạm vi này; contract test đối chiếu bảng với OpenAPI để phát hiện route thêm/bỏ.

| Method | Route | Code | Quyền/input chính |
| --- | --- | --- | --- |
| POST | `/api/auth/login` | ✅ | Public; email/password; không áp quy tắc password mới vào login; giới hạn theo email: 10 lần sai/15 phút → 429 `AUTH_LOGIN_RATE_LIMITED` + `Retry-After` (BE#141); audit chỉ cần INSERT, không SELECT |
| POST | `/api/auth/login-firebase` | ✅ | Public; Firebase ID token JSON string; Google verified/revocation |
| POST | `/api/auth/first-login/verify` | ✅ | Public; BE#235 challengeToken + mã 6 số của lần đăng nhập đầu (tài khoản Chuyên viên do quản trị tạo); 5 lần sai thì khoá mã |
| POST | `/api/auth/first-login/google` | ✅ | Public; BE#235 challengeToken + Google ID token đúng email tài khoản; liên kết Google nếu chưa có |
| POST | `/api/auth/first-login/resend` | ✅ | Public; BE#235 gửi mã mới, 1 lần/phút, 5 lần/giờ mỗi tài khoản → 429 `OTP_RATE_LIMITED` |
| POST | `/api/auth/register` | ✅ | Alias Trainee; deprecated, cùng proof/validation |
| POST | `/api/auth/register/trainee` | ✅ | Public; toàn bộ form + registrationToken; server gán role |
| POST | `/api/auth/register/organization` | ✅ | Public; form organization + registrationToken; owner/org atomic; phone conflict409/errors.organizationPhoneNumber; username tùy chọn (luật Trainee, trùng409 USERNAME_EXISTS) |
| POST | `/api/auth/registration/request-otp` | ✅ | Public; email; gửi mã đầu, không tạo account |
| POST | `/api/auth/registration/verify-otp` | ✅ | Public; email/OTP sáu số; trả proof, không tạo account |
| POST | `/api/auth/resend-verification` | ✅ | Public; gửi OTP mới sau cooldown; không gửi link mới |
| POST | `/api/auth/verify-email` | ✅ | Deprecated; chỉ link pending legacy |
| POST | `/api/auth/refresh` | ✅ | Public; refresh token; 10 request/IP/phút/instance |
| POST | `/api/auth/logout` | ✅ | Bearer; revoke family hiện hành |
| POST | `/api/auth/logout-all` | ✅ | Bearer; revoke mọi family và push binding |
| GET | `/api/auth/me` | ✅ | Bearer; profile + ETag; signed URL avatar nếu có |
| PATCH | `/api/auth/me` | ✅ | Bearer + If-Match; fullName/username/dob/gender/phoneNumber; personal phone conflict409/errors.phoneNumber |
| PUT | `/api/auth/devices` | ✅ | Bearer + X-Installation-Key; UUID/token binding |
| DELETE | `/api/auth/devices/{deviceUuid}` | ✅ | Bearer + X-Installation-Key; revoke push binding |
| POST | `/api/auth/forgot-password` | ✅ | Public; email; 202 chung, Google-only không tự tạo password |
| POST | `/api/auth/reset-password` | ✅ | Public; email + mã OTP 6 số (Redis, 10 phút, sai 5 lần khóa) + newPassword; one-use/revoke/audit |
| POST | `/api/auth/change-password` | ✅ | Bearer + currentPassword/newPassword; live family kiểm dưới khóa |
| POST | `/api/auth/google/onboarding/complete` | ✅ | Public + proof15m; trainee/organization (alias tên role);201 authentication; cùng input replay409 AlreadyCompleted → exchange recovery |
| POST | `/api/me/link-google` | ✅ | Bearer + currentPassword + Google token; giữ role/tenant/email |
| POST | `/api/me/password` | ✅ | Bearer + Google idToken đăng nhập trong 5 phút của UID đã link + newPassword; chỉ Google-only; 204, revoke mọi phiên/reset proof + audit atomic |
| GET | `/api/organizations/me` | ✅ | OrganizationUser; profile tổ chức + ETag |
| PATCH | `/api/organizations/me` | ✅ | OrganizationUser + If-Match; name/address/phoneNumber; phone conflict409/errors.phoneNumber |
| POST | `/api/me/avatar/upload` | ✅ | Bearer + If-Match; multipart IFormFile `file` |
| POST | `/api/me/avatar/upload-intent` | ✅ | Bearer; contentType/contentLength; signed PUT5m |
| POST | `/api/me/avatar/complete` | ✅ | Bearer + If-Match; uploadId; receipt replay24h |
| GET | `/api/me/avatar` | ✅ | Bearer; lấy signed S3 URL5m, URL đọc không cần API Bearer |
| DELETE | `/api/me/avatar` | ✅ | Bearer + If-Match; reference/audit/cleanup atomic |

## Kiểm chứng và phần chưa xong

| Nhóm | Source/test | Còn cần nghiệm thu |
| --- | --- | --- |
| Local auth/password | ✅ PostgreSQL restricted role, replay, family/lifecycle, rollback và HTTP regression | ❌ Migration password gate/deployment, Mailgun thật và latency Azure của binary mới |
| OTP/register | ✅ Form → OTP → proof → account → login, quota/cooldown/collision có regression | ❌ FE form hoàn chỉnh và inbox OTP trên bản deploy mới |
| Google | ✅ Nested proof + alias; session atomic; bearer/refresh/recovery HTTP; RLS/race/rollback/lock timeout PostgreSQL; provider giả | ❌ Migration onboarding Supabase, Firebase project thật, FE/Mobile integration |
| Profile/organization | ✅ Converter giữ omitted/null; OpenAPI có field, header và role đúng; ETag regression | ❌ Client/deployment PATCH trên binary mới |
| Organization phone | ✅ Cả email/Google/PATCH map đúng constraint; PostgreSQL migration/history, runtime role, race/rollback/proof retry và lifecycle có test; Supabase preflight/index/history đã xác minh 06/10/2026 | ❌ Smoke test binary đích/FE cho409 và proof retry; DB update không chứng minh binary có mapping mới |
| Avatar | ✅ Decoder, pin ETag, bounded/fragmented stream; PG lease/rollback/recovery/cleanup/race và SDK signing offline | ❌ IAM/CORS/object AWS thật, crash/timeout production, tab ẩn danh đọc ảnh thật |
| Device | ✅ Installation proof/family/rotate/revoke có source/test | ❌ FCM thật và client secure installation storage |
| Swagger | ✅ Schema PATCH/multipart/proof/enum/headers và security metadata; relative server `/`; HTTP contract checks | ❌ OpenAPI/binary deploy mới; không chứng minh provider hoạt động |

Không đánh dấu toàn bộ audit hoàn tất từ bảng này. Google unlink và module ngoài auth không nằm trong đợt này. Tạo password local đầu tiên cho Google-only đã có (`POST /api/me/password`, 12/10/2026); `GET /api/auth/me` trả `hasLocalLogin`/`googleLinked` để FE chọn đặt hay đổi mật khẩu. Không reset DB, thêm Redis hoặc sửa billing/training flow.

## Test tay sau khi deploy

- [Google onboarding/link](google-auth-manual-test.md).
- [Trùng số điện thoại tổ chức, proof retry và PATCH ETag](organization-phone-manual-test.md).
- [Trùng số cá nhân độc lập, proof retry, PATCH ETag và migration](personal-phone-uniqueness.md). Supabase index đã áp07/10/2026; binary/FE cần nghiệm thu409 riêng.
- [Local password recovery/Google exchange](auth-local-google-manual-test.md).
- [OTP/register cả hai loại tài khoản](registration-payos-manual-test.md) — chỉ dùng phần register khi test auth.
- [Avatar và link S3 trong tab ẩn danh](avatar-manual-test.md).

Swagger: dùng ETag từ GET cho PATCH/upload/delete; missing428, malformed400, stale412. Profile cá nhân bỏ qua giữ nguyên, null xóa DOB/gender/phone; fullName/username null giữ nguyên. Profile tổ chức field gửi null/rỗng bị từ chối. Installation secret không phải JWT/OTP/FCM token; tạo ngẫu nhiên32byte và giữ cùng UUID.
