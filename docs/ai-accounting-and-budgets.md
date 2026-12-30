# Vận hành hạn mức AI trên BE (#270–#272)

## Điều kiện đưa vào sử dụng

Áp dụng tuần tự sáu migration từ `20261230100000_AddAiTokenPolicyCreation` tới `20261230123000_AiBudget` bằng tài khoản migration trên bản sao thử nghiệm trước. Kiểm tra quyền runtime khi đăng nhập bằng vai trò của API. Các hàm sửa định nghĩa có kiểm tra đoạn SQL gốc. Nếu lệch phiên bản, dừng và đối chiếu định nghĩa thực tế.

1. [Kiểm kê các gói, báo giá và chính sách đang dùng](billing-v7-rollout.md). Tạo mới chính sách chỉ dùng `tokens`. Giữ đơn vị của các khoản đã cấp, giao dịch cũ và lịch sử. Chốt phương án riêng cho từng trường hợp chưa khớp. Không tự quy đổi lượt.
2. Nếu chưa có cấu hình thì BE tiếp tục [hợp đồng cũ](organization-ai.md). Các yêu cầu cũ không có bản ghi giữ tiền vẫn đi hết quy trình cũ. Việc áp migration tự nó chưa bật cơ chế tính mới.
3. Trên môi trường thử, xác minh bằng một câu hỏi có trích dẫn, một lần bị từ chối, một lần mất phản hồi và một câu nhiều lần gọi. So từng mã cuộc gọi và chi phí với cổng. Nhà cung cấp phải thực thi giới hạn trước **từng lần** gọi. BE chỉ đặt giới hạn trước khi gửi yêu cầu và kiểm tra báo cáo khi nhận lại. Nếu cổng chưa hỗ trợ thì giữ nguyên cấu hình cũ.
4. Xác minh giá vốn, số tiền tối đa tuyệt đối và [doanh thu dịch vụ](ai-subsidy-revenue.md). Dùng Test trên môi trường riêng trước khi quyết định Live. Test thay đổi quỹ của toàn bộ yêu cầu học viên mới trong môi trường đó. Hạn mức cá nhân và token trả trước vẫn có hiệu lực.
5. Muốn dừng yêu cầu mới, ghi phiên bản Paused và giữ tiến trình xử lý các yêu cầu cũ. Đối chiếu mọi khoản đang giữ rồi sửa tiến bằng migration mới khi cần. Giữ nguyên lịch sử, giá và biên nhận. Không hạ bản API về phiên bản chưa hiểu các yêu cầu đang giữ.

## Giao tiếp với dịch vụ AI

BE bổ sung `accounting` vào payload gửi khi có hợp đồng. Phiên bản 1 có `version`, `model`, `price_version`, `input_rate`, `cached_rate`, `output_rate`, `max_calls`, `max_output_tokens`, `max_external_vnd` và `max_cost_vnd`. Tổng token của mọi lần gọi phải nằm trong số đã giữ. Giới hạn đầu ra cũng tính cộng dồn. Trước khi gọi tiếp, dịch vụ kiểm tra cả phần tối đa có thể phát sinh. Dùng request ID cũ để tra cứu sau timeout.

Ví dụ phần usage trả về cho một câu hỏi. Các số chỉ dùng để thử.

```json
{
  "accounting_version": 1, "model_version": "fixture", "provider_units": 3400,
  "input_tokens": 3000, "output_tokens": 400,
  "calls": [
    {"call_id": "first", "model": "fixture", "input_tokens": 3000,
     "cached_input_tokens": 500, "output_tokens": 400, "system_retry": false, "external_vnd": 0}
  ]
}
```

- Mỗi mã cuộc gọi trong một yêu cầu tính một lần. Hai dòng cùng mã nhưng khác nội dung phải đối soát. Tổng kỹ thuật gồm cả lần thử lại của hệ thống. Không cộng thêm lịch sử, phí token cache, nội dung công cụ đã nằm trong đầu vào.
- Với câu trả lời hoặc bản nháp hợp lệ, người dùng trả tổng token vào và ra của các lần có `system_retry=false`. Giữ 5.000 và trả 3.400 thì nhả 1.600. Khi thiếu bằng chứng hoặc bị chặn an toàn, báo cáo hợp lệ cho phép trả lại toàn bộ token. Vẫn ghi giá vốn.
- Giá vốn theo VND bằng tổng `((input − cached) × inputRate + cached × cachedRate + output × outputRate) / 1.000.000 + external_vnd` trên các cuộc gọi, làm tròn lên một lần. Giữ trước theo giá cao nhất trong ba đơn giá nhân số token giữ chia một triệu, cộng trần ngoài, làm tròn lên. Giá bán không tham gia phép tính.
- Khi thiếu usage, tổng sai hoặc vượt trần, giữ yêu cầu để đối soát. `404` không đúng hợp đồng cũng chưa đủ chứng minh bên AI chưa nhận. Không gửi câu hỏi mới chỉ vì tra cứu thất bại.
- Nếu đã giữ tiền và nhận `400/422` không rõ lý do hoặc `409/503` không xác định được kết quả, giữ cả token và tiền để đối soát. Khi tra cứu, chỉ chấp nhận `404 AI_REQUEST_NOT_FOUND` nếu không kèm số liệu sử dụng và mã yêu cầu khớp khi có. Nếu cổng trả thông tin mâu thuẫn, tiếp tục đối soát bằng mã ban đầu.

## API cho PlatformAdmin

Dùng `Idempotency-Key` riêng cho từng thay đổi. Khi mất phản hồi gửi lại đúng khóa và nội dung. Các API sau yêu cầu phiên còn hiệu lực.

| Thao tác | Ý nghĩa |
|---|---|
| GET /api/admin/ai/budget?month=2026-12-01 | Chọn ngày đầu tháng Việt Nam. Xem cấu hình hiện hành và các ngày có phát sinh, theo quỹ và tổ chức. |
| PUT /api/admin/ai/budget | Gửi `expectedRevision` vừa đọc, bắt đầu bằng 0. Nếu gặp `AI_BUDGET_CHANGED`, tải lại để đối chiếu. |
| POST /api/admin/ai/revenue/{quotationItemId} | Ghi nhận phần dịch vụ thực đã xác minh, kèm tham chiếu chứng từ. |
| GET /api/admin/ai/requests/{requestId} | Đọc thông tin kỹ thuật và các lần gọi đã xác minh. |
| POST /api/admin/ai/requests/{requestId}/reconcile | Tra cứu kết quả với mã cũ. |
| POST /api/admin/ai/requests/{requestId}/close-free | Sau 24 giờ kể từ khi vào NeedsReconcile, kiểm tra và gửi `{"reason":"…"}` khi không xác minh được và không còn lượt tra cứu đang chạy. Đóng miễn phí, chặn kết quả muộn. |
| POST /api/admin/ai/requests/{requestId}/refund | Với kết quả đã tính token và xác nhận lỗi hệ thống, gửi lý do. Bù một lần vào đúng khoản gốc hoặc ngày gốc. Giữ nguyên `consumedUnits` và đọc thêm `refundedUnits`. |

Trên báo cáo, kiểm tra `heldVnd`, `spentVnd`, `pending`, `overdue` và `unresolvedCost`. Khoản phí nhà cung cấp chưa xác minh có thể còn giữ sau khi đã miễn phí cho người dùng. Theo dõi với nhà cung cấp riêng. Hoàn token không xóa giá vốn. Khi điều chỉnh giảm doanh thu, nếu vượt trần mới, ngừng nhận yêu cầu cần quỹ đó.

## Cấu hình và luồng học viên

- `mode` nhận Test, Live hoặc Paused. Khi mở, Admin xác nhận `providerVerified` sau khi thử và điền `model`, `priceVersion`, ba đơn giá theo triệu token, `maxExternal`, `maxTokens`, `maxOutput`, `maxCalls`, `perRequestVnd`, `perMinute`, `concurrent`. Giới hạn tần suất và số đang chạy theo tài khoản. Chọn trần đầu ra nhỏ hơn số token giữ của từng chính sách cần chạy.
- `daily`, `monthly` giới hạn trợ cấp thật toàn hệ thống. `commonMonthly` giới hạn phần hỏi chung và bài đọc. `testDaily`, `testMonthly` thuộc quỹ thử độc lập. Tất cả theo VND. Cờ test do BE quyết định. Trần của tổ chức theo tháng là 5% doanh thu thuần đủ điều kiện phân bổ trong tháng, làm tròn xuống.
- BE tìm tổ chức từ buổi học hoặc kết quả thuộc học viên. Nếu quỹ đó cạn thì câu có ngữ cảnh bị chặn. Học viên có thể hỏi câu mới độc lập nếu quỹ chung và hạn mức cá nhân còn đủ.
- Cấu hình thử đề xuất cho TraineeAnswer là `reserveUnits=8000`, `dailyUnits=8000` và đầu ra tối đa 4096. Khi chốt 2.500, còn 5.500 nên chưa đủ giữ thêm một câu. Mốc đổi ngày dùng Asia/Ho_Chi_Minh.
- GET /api/ai/trainee/quota mặc định cho câu chung. Có thể truyền `kind=Training&trainingId=…`, `kind=Result&sessionId=…` hoặc `kind=Learn&postId=…&versionId=…`. Khi `blockedByBudget=true`, giữ số token cá nhân, hiển thị chưa đủ quỹ và vẫn cho đọc. `resetsAt` chỉ nói về hạn mức cá nhân. POST kiểm tra lại trong giao dịch và có thể trả 409 `AI_TRAINEE_BUDGET_EXHAUSTED`, 429 `AI_REQUEST_LIMIT` hoặc 503 `AI_POLICY_UNAVAILABLE`. Không tự gửi lại khi quỹ cạn.

## Kiểm chứng cục bộ ngày 30/12/2026

Nền BE `b362e2a`. PostgreSQL 17 riêng, đăng nhập hạn chế cho các hàm xử lý yêu cầu. Dùng bộ cung cấp AI và PayOS giả lập. Các nhóm dưới đây có ca trùng nhau. Không cộng hai lượt thành tổng số ca.

| Lượt chạy | Kết quả | Phạm vi |
|---|---|---|
| Hồi quy trước khi siết kiểm tra cuối | 76/76 đạt | Chính sách, thanh toán, nạp thêm, phân bổ doanh thu, yêu cầu AI, học viên, báo cáo kỹ thuật |
| Kiểm tra lại sau khi siết kiểm tra mã yêu cầu và model | 44/44 đạt | Hạn mức, hoàn token, đối soát, phân quyền, các ca thanh toán và kết nối AI liên quan |

Có thể chạy lại trong thư mục Fire3D khi đã cấu hình kết nối PostgreSQL test theo hướng dẫn của repo. Luôn dùng database có thể bỏ sau thử nghiệm.

```powershell
$regression = 'Organization_ai_|OrganizationAiAdapterTests|Ai_policies|Trainee_daily_usage|Quota_policy_and_discount|BillingUpgradeTopUpTests|OrganizationAiConfigurationTests|Ai_HTTP_policies|Ai_pins_the_sources|ProviderAccountingTests|AiCharge|AiSubsidy|AiBudget|Ai_charge_|Ai_subsidy_|Ai_budget_|Trainee_ai_uses_daily_quota_|BillingAdminRouteTests|AiContractV2Tests'
$focused = 'Ai_budget_|Ai_charge_|Admin_reads_organization_ai_|Top_up_grants_quota_|OrganizationAiAdapterTests|Client_roles_have_no_privileges_on_public_relations|ProviderAccountingTests|Ai_HTTP_policies|Trainee_ai_HTTP'
foreach ($group in @($regression, $focused)) {
    $filter = (($group.Split('|') | ForEach-Object { "FullyQualifiedName~$_" }) -join '|')
    dotnet test Fire3D.AuthTests --filter $filter
    if ($LASTEXITCODE -ne 0) { throw 'Test run failed' }
}
```

- #270 kiểm tra tạo mới qua HTTP, dữ liệu cũ theo lượt, phát lại giao dịch, hạn mức theo ngày và thanh toán báo giá cũ.
- #271 tái hiện trường hợp tra cứu nhận 404 sai cấu trúc. Sau sửa, BE giữ yêu cầu chờ đối soát. Kiểm tra cả báo cáo lặp, sai mã, sai model, thiếu số liệu, vượt mức giữ, miễn phí, yêu cầu hoàn trùng và kết quả đến sau quyết định đóng miễn phí.
- #272 kiểm tra giới hạn ngày và tháng theo giờ Việt Nam, quỹ chung, quỹ thử, ngữ cảnh công trình chưa có doanh thu, phân bổ 60 triệu cho 6 tháng và điều chỉnh giảm. Một thử nghiệm phát 1.000 tác vụ với 10 học viên, tối đa 24 kết nối và mỗi khóa gửi hai lần. Khi chỉ đủ quỹ cho một câu, hai lần thành công trả về cùng một mã, database có một yêu cầu và giữ tổng cộng 8.000 VND theo giá giả lập.
- Bộ test HTTP thanh toán rút gọn không có bảng AI. Hàm đọc token ở đó giả định chưa hoàn. Bộ kiểm tra hoàn dùng migration thật trong PostgreSQL. Các API quản trị quỹ mới được thử qua lớp gọi cơ sở dữ liệu. Chưa nghiệm thu trình duyệt hoặc thao tác Swagger với phiên quản trị thật.
- Trước khi mở Live còn cần diễn tập nâng cấp trên bản sao dữ liệu đang vận hành, kiểm tra chuyển ngày khi còn khoản chờ, nhiều tổ chức thật, giá vốn và số lần gọi khớp cổng AI. Không có MCP hoặc hội thoại nhiều lượt trong phạm vi này.
