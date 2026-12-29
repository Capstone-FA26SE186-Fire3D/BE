# BE #268 · Phân loại mẫu và kiểm tra điều kiện bật

[Xem bộ kiểm thử, kết quả chạy và phạm vi dữ liệu đã đối chiếu](category268-verification.md).

**Luồng quản trị** · Tạo loại và gửi thẩm định. Có thể soạn mẫu cho cả loại ẩn hoặc chờ duyệt. Khi đã được chuyên viên duyệt, đến ngày hiệu lực tại Việt Nam và có đủ mẫu, Admin tự bật loại. Các mẫu trong thư viện không tự áp vào công trình. Điều kiện phát hành nội dung trên từng hạ tầng vẫn giữ nguyên.

## Hợp đồng HTTP

Đọc `GET /api/admin/building-categories` bằng PlatformAdmin. Chỉ chuyển sang luồng tự động khi `supportsTemplateCategories` là `true`. Khi cờ vắng hoặc tắt, tiếp tục dùng [luồng thủ công](building-category-review.md). Ví dụ rút gọn khi đã bật tính năng

```json
{
  "supportsReview": true,
  "supportsTemplateCategories": true,
  "items": [{
    "code": "School",
    "templateCounts": {"inHours": 2, "offHours": 2},
    "isActive": true, "activationBlockers": [], "etag": "\"7\""
  }]
}
```

1. Gửi `POST /api/admin/library/items` với `Idempotency-Key`. Truyền nguyên mã loại, kể cả chữ thường. Mã mục thư viện độc lập với mã loại.

```json
{"kind":"ScenarioTemplate","code":"TPL-DEMO-001","buildingCategoryCode":"School"}
```

2. Mã loại bắt buộc cho mẫu mới khi chế độ tự động đang bật. Dữ liệu cũ chưa xác định được loại vẫn đọc với giá trị `null`. Mục thiết bị và mẫu tiêu chí không nhận mã loại. Đọc lại trường này ở kết quả tạo, danh sách hoặc chi tiết mục. Khi mất phản hồi tạo, gửi lại đúng khóa và nội dung ban đầu. Bản trả lại từ lịch sử lệnh có thể thiếu trường mới. Dùng GET để lấy trạng thái mới nhất.
3. Lưu nháp theo [hợp đồng thư viện](learn-library.md). Khi xuất bản mẫu đã phân loại qua `POST /api/admin/library/versions/{id}/publish`, `payload.state.workingHours` phải là `InHours` hoặc `OffHours`. Dùng ETag của phiên bản. Để ẩn hoặc khôi phục, dùng `PATCH /api/admin/library/items/{id}` và ETag của mục.
4. Tải lại danh mục sau publish, ẩn hoặc khôi phục. Mỗi mục đang bật chỉ đóng góp một lượt theo bản Published có số phiên bản lớn nhất. Nháp mới, bản có số nhỏ hơn, mục chưa phân loại và giờ không hợp lệ không đóng góp thêm lượt. Dùng `If-Match` với ETag mới của loại khi bật bằng `PUT /api/admin/building-categories/{code}`. School và Apartment giữ ngoại lệ về mẫu của #265.
5. Sau chuyển đổi `GET /api/admin/building-categories/{code}/templates` chỉ có giá trị tra lịch sử ghim. PUT với ETag đúng định dạng trả 409 `TEMPLATE_LINKING_AUTOMATIC`, kể cả khi ETag đã cũ. Hãy tải lại danh mục và chuyển sang quản lý mẫu ở thư viện. Không dùng cặp cũ để tính tổng.

| Phản hồi | Cách xử lý |
|---|---|
| 400 VALIDATION_ERROR | Xem `errors.buildingCategoryCode` và chọn mã đang có |
| 401 hoặc 403 | Kiểm tra đăng nhập và quyền PlatformAdmin |
| 409 LIBRARY_CODE_EXISTS hoặc IDEMPOTENCY_KEY_CONFLICT | Kiểm tra mã mục và nội dung gửi lại |
| 409 TEMPLATE_IN_USE | Xuất bản mẫu thay thế cùng giờ hoặc tắt loại trước |
| 412 hoặc 428 | Đọc lại đúng tài nguyên, đối chiếu trước khi gửi If-Match |
| 422 CONTENT_INVALID | Xem `issues` và `errors` tại `payload.state.workingHours` |
| 422 CATEGORY_NOT_READY | Xem `errors.activationBlockers` gồm NotApproved, NotEffective, MissingInHoursTemplate hoặc MissingOffHoursTemplate |

## Quy trình vận hành

**Ví dụ** · Khi tạo loại Nhà thi đấu, số mẫu là 0/0. Sau khi xuất bản một mẫu trong giờ và một mẫu ngoài giờ, số lần lượt chuyển thành 1/0 và 1/1. Nếu chuyên viên chưa duyệt thì hệ thống vẫn trả `NotApproved`. Sau khi được duyệt và đến ngày hiệu lực, Admin mới có thể bật loại. Nếu muốn chuyển mẫu ngoài giờ duy nhất thành mẫu trong giờ khi loại đang bật, hãy xuất bản một mẫu ngoài giờ khác trước. Việc lưu nháp chưa làm thay đổi số đếm.

Thử trước trên bản sao đã sao lưu. Chạy script bằng tài khoản quản trị có quyền đọc đủ dữ liệu, qua kết nối `psql` đã xác định đúng môi trường. Dùng thư mục làm việc riêng ngoài Git, giữ các tệp CSV và kết quả kiểm kê trong vùng giới hạn truy cập. Các script dùng đường dẫn tương đối tới thư mục chứa script, còn hai tệp CSV nằm ở thư mục đang chạy lệnh.

Tài khoản chuyển dữ liệu cần có quyền tạo bảng và view tạm, đọc dữ liệu danh mục và thư viện, cập nhật mục thư viện, danh mục và cờ chuyển chế độ, cùng quyền gọi `content_invalidate`. Không cần cấp quyền gọi các hàm nội bộ `bc268_*`. Khi thay đổi điều kiện kích hoạt hoặc cách chọn phiên bản mới nhất, hãy đối chiếu lại phần kiểm tra trong `category268-apply.sql` với `AutoCounts.sql` và `AutoAdmin.sql`.

1. Khi còn ở #267 chạy `psql -X -v ON_ERROR_STOP=1 -f category268-preflight.sql` từ đường dẫn chứa script hoặc thay bằng đường dẫn đầy đủ. Đối chiếu database, role, danh sách mẫu đang dùng và đã tắt, lần xuất bản hiện hành và liên kết ghim. Điều tra mọi trường hợp dùng chung, giờ không khớp hoặc mã mục mơ hồ. Nếu quyền đọc bị giới hạn bởi chính sách dữ liệu, script sẽ dừng. Không dùng báo cáo dở dang để gán loại.
2. Áp migration `20261229150000_AutomaticCategoryTemplates` sau #267 bằng quy trình migration của BE. Triển khai BE hỗ trợ mới lên đủ các instance trước khi chuyển. Cờ mặc định tắt. Không cấp cho runtime quyền cập nhật chế độ.
3. Xuất CSV với `psql -qX -f category268-inventory.psql -o review268.csv`. Giữ một bản gốc. Kiểm tra ID mục và mã cụ thể cùng phiên bản, hash và giờ qua hồ sơ độc lập. Chỉ chỉnh hai cột cuối. Điền `category_code` và `family` cho tám mục đã xác minh. CC-01, CC-02 thuộc Apartment. TH-01, TH-02 thuộc School. Mỗi cặp có đúng một bản trong giờ và một ngoài giờ. `family` là nhãn đối chiếu do người duyệt nhập. Không lấy tiền tố mã làm bằng chứng.
4. Với mẫu bổ sung đã đối chiếu riêng, chỉ điền `category_code`. Giữ các ô trống ở dạng CSV NULL không có dấu ngoặc kép. Giữ nguyên mọi mục đang tắt, kể cả 12 mẫu PC06 cũ. Nếu kiểm kê khác dự kiến, dừng và làm rõ trước khi chạy. Không tự nhân bản hay tự gán các mẫu dùng chung. Nếu ảnh hưởng loại đang bật, xử lý liên kết thủ công, kiểm kê lại từ đầu.
5. Đặt thêm `approved268.csv` bên cạnh `review268.csv`. Người kiểm tra lập danh sách riêng theo bảng dưới. Dùng hồ sơ xuất bản và mã đầy đủ để đối chiếu nội dung từng mẫu, ID và phiên bản. Không tạo danh sách này bằng cách sao chép các cột từ tệp đề xuất, vì thao tác đó cũng sao chép lỗi gán nhầm. Giữ bản đã kiểm tra ở nơi chỉ đọc trong lúc chạy.
6. Chạy `psql -X -f category268-cutover.psql` với đường dẫn đầy đủ tới script. Script đối chiếu cả hai CSV trong giao dịch có khóa, cập nhật mục, kiểm tra các loại đang bật, tăng phiên bản danh mục và chuyển chế độ. Bất kỳ lỗi nào trước COMMIT đều hủy giao dịch. Database mới không có mẫu dùng hai CSV chỉ có tiêu đề. Gọi lại khi đã bật sẽ bỏ qua phần ghi.
7. Đọc lại danh mục Admin và thư viện. Đối chiếu riêng tám mẫu gốc, mỗi loại School và Apartment có 2 mẫu trong giờ và 2 mẫu ngoài giờ. Tổng toàn thư viện có thể cao hơn khi đã có mẫu bổ sung. Kiểm tra các ID đã tắt, tổng số phiên bản, payload hash và các kịch bản đã áp dụng. Theo dõi lỗi 409, 412, 422, thời gian chờ khóa và lỗi đọc danh mục.

### Tệp đối chiếu độc lập

Dòng đầu của `approved268.csv` phải đúng thứ tự sau.

```csv
item_id,code,version_id,payload_hash,hours,category_code,family
```

| Mục trong thư viện | Cách ghi trong tệp đối chiếu |
|---|---|
| 8 mẫu gốc | Mỗi mẫu một dòng, điền đủ 7 cột với đúng phiên bản Published hiện hành |
| Mẫu bổ sung mới được gán trong lần chuyển | Mỗi mẫu một dòng, để trống `family` |
| Mẫu bổ sung đã có loại từ trước, mẫu ngừng dùng hoặc giữ nguyên chưa phân loại | Chỉ có trong kiểm kê `review268.csv` |

Khi gặp `Template approval mismatch`, so từng ID, mã, phiên bản, hash, giờ, loại và nhãn. Giữ chế độ thủ công đến khi đối chiếu xong. Việc sửa cả hai tệp theo cùng một nguồn sai sẽ làm mất giá trị kiểm tra độc lập.

**Phục hồi** · Trước COMMIT, giữ chế độ thủ công và sửa bản kiểm kê. Sau COMMIT, tạm dừng ghi, kiểm tra mọi thay đổi kể từ khi chuyển. Chỉ xem xét quay lại nếu mọi loại đang bật còn đủ liên kết cũ hợp lệ và mọi phiên bản BE tương thích. Ưu tiên migration sửa tiến. Nếu dữ liệu không tương thích, phục hồi đồng bộ bản sao database và API đã kiểm tra. Không xóa bảng liên kết, không tự đổi cờ trong production.
