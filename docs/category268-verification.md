# Kiểm chứng BE [#268](https://github.com/Capstone-FA26SE186-Fire3D/BE/issues/268)

Nhánh `feature/268-automatic-category-templates` xuất phát từ `origin/main` tại `fa4043f`. [Hợp đồng API và hướng dẫn chuyển dữ liệu](automatic-category-templates.md).

## Cách đọc kết quả

| Tình huống | Bằng chứng trong Fire3D.AuthTests |
|---|---|
| Nâng cấp xong vẫn tạo được mẫu theo cách cũ | `Category268_schema_starts_manual_and_preserves_legacy` |
| Chuyển chế độ, gửi lại yêu cầu cũ, thiếu mã, mã sai, sai quyền, trùng lệnh, xem trang hai | `Category268_create_replay_preserves_old_keys_and_rejects_wrong_categories` |
| Hợp đồng OpenAPI và vòng đời nháp qua HTTP, sửa giờ rồi xuất bản | `Category268_openapi_and_http_draft_hours_match_the_automatic_contract` |
| Có nhiều phiên bản, giờ sai, nháp mới hơn, mẫu cũ chưa xếp loại | `Category268_counts_choose_one_published_version_per_active_classified_item` |
| Thử xuất bản giờ không hợp lệ, xuất bản sai thứ tự, tắt, mở lại và kiểm tra lịch sử thao tác | `Category268_guard_publish_hours_hide_restore_and_lower_version` |
| Từ 0/0 tới 1/1, duyệt và bật riêng, từ chối gắn tay, kiểm tra ETag và đổi giờ | `Category268_automatic_activation_checks_hours_approval_and_latest_etag` |
| Hai Admin cùng thao tác khi chỉ còn một mẫu cần giữ | `Category268_two_admins_cannot_remove_last_slot_or_publish_it_away` |
| Từ chối bản kiểm kê sai, liên kết dùng chung, chạy lại không đổi lịch sử và các mẫu đã tắt | `Category268_inventory_is_verified_and_cutover_preserves_versions_and_disabled_items` |

Một bài kiểm thử có thể đi qua nhiều bước. Bài đồng thời ghép ba cặp yêu cầu qua HTTP và kiểm tra trạng thái sau cùng. Bộ kiểm thử phân biệt dữ liệu do tài khoản quản trị chuẩn bị với lệnh nghiệp vụ qua API dùng tài khoản chỉ thuộc `fire3d_api`.

## Chạy lại trên môi trường biệt lập

Từ thư mục `Fire3D`, sau khi restore, dùng PostgreSQL 17 có pgvector, Redis cục bộ và cấu hình test của dự án. Đặt `FIRE3D_TEST_ADMIN_CONNECTION` tới máy local có quyền dựng database và role, `FIRE3D_TEST_RUNTIME_LOGIN=1`, `FIRE3D_TEST_DOCS` trỏ đến bộ Docs và `FIRE3D_TEST_REDIS_PORT` đúng cổng. Kiểm tra số bài đã chạy và số bị bỏ qua trong kết quả.

```powershell
dotnet build Fire3D.slnx --no-restore -m:1
dotnet test Fire3D.AuthTests --no-build --filter "FullyQualifiedName~Category268|FullyQualifiedName~Category265|FullyQualifiedName~Library|FullyQualifiedName~Content"
dotnet test Fire3D.IfcTests --no-build
```

## Kết quả local ngày 30/12/2026

Mã BE tại `3532aff`, .NET SDK 10.0.402, PostgreSQL 17. Khi chạy nhóm SQL của IFC, đặt thêm `FIRE3D_IFC_TEST_CONNECTION` tới PostgreSQL thử nghiệm trên loopback.

| Bộ kiểm tra | Kết quả |
|---|---|
| Build solution | Thành công, 0 lỗi và 0 cảnh báo |
| AuthTests theo bộ lọc trên, database khởi tạo từ #267 | 37 đạt, 1 lỗi, 0 bỏ qua. Cả 8 bài #268 và 3 bài #265 đều đạt |
| Chạy lại bài lỗi `Remove_revision_style_migration` trên database trống | 1/1 đạt. Bài này cần khởi tạo một mốc cũ hơn #267. Khi dùng bản có sẵn #267, EF Core đã cố chạy migration ngược và bị chặn |
| IfcTests | 218 đạt, 5 lỗi khởi tạo Testcontainers, 0 bỏ qua. Cả 11 bài SQL dùng kết nối PostgreSQL chỉ định đều đạt và đã nằm trong 218 bài |

Năm bài còn thiếu bằng chứng thuộc `PlaytestEntitlementContainmentTests` (2), `IfcWriteSqlTests` (2) và `ScenarioStoreTests` (1). Testcontainers báo `DockerUnavailableException` trên cả hai đầu kết nối Docker Desktop. Cần chạy lại bộ IFC khi Docker Engine phản hồi. Chưa chạy toàn bộ AuthTests ngoài bộ lọc trên.

## Đối chiếu số liệu

- Lần đầu, cả 5 bài #268 lúc đó đều dừng ở migration do chuỗi SQL cần thay xuất hiện hai lần. Sau khi chọn vị trí duy nhất, 7 bài đầu tiên chạy đạt trên database dựng từ đầu. Bộ kiểm tra sau đó bổ sung hợp đồng OpenAPI và luồng nháp qua HTTP.
- Trên bản thử từ #267, tài khoản quản trị đọc được kiểm kê. Tài khoản chỉ có SELECT và bị giới hạn theo dòng gặp lỗi như dự kiến. Khi gặp lỗi này, dừng và kiểm tra quyền của tài khoản chạy script.
- Lần chuyển dữ liệu thử đầu bị hủy khi quyền ghi sự kiện thay đổi thư viện chịu ảnh hưởng của chế độ kiểm kê. Sau sửa, chỉ thao tác ghi sự kiện chạy theo chính sách của hàm ghi. Chạy script hai lần trên dữ liệu giả lập vẫn cho tổng cộng 8 sự kiện, 20 phiên bản, 12 mục tắt chưa gán loại với revision 1 và 8 mục đang bật với revision 2. Apartment và School đều có 2 mẫu trong giờ và 2 mẫu ngoài giờ.

**Phạm vi bằng chứng** · Dữ liệu mẫu được tạo riêng cho test. Chưa đối chiếu ID và mã thật của 8 mẫu đang dùng, 12 mẫu ngừng dùng hay kịch bản đã áp dụng trên production. Trước khi chuyển cần kiểm kê và duyệt CSV của đúng môi trường. Không đưa CSV thực tế vào Git.
