# Thẻ xác nhận vị trí AI — 09/12/2026

Branch `feature/shared-depot-route-planning`, HEAD `9b6f51ba349e26b2b71a8d325f220e31df2acd56`. Giữ nguyên các sửa đang có; chưa stage/commit/push.

## Nguyên nhân và thay đổi

Mỗi thao tác xác nhận map trước đây tăng phiên bản proposal rồi vô hiệu hóa/tạo lại cả bộ thẻ. WPF cũng chỉ so trạng thái/kết quả khi tái sử dụng thẻ, nên một thẻ cùng trạng thái nhưng payload mới có thể giữ nội dung cũ.

- Xác nhận map cập nhật ngay thẻ điểm đó thành Completed (badge **Đã xác nhận**); giữ ID/vị trí của bộ thẻ và cập nhật snapshot đề xuất cùng các điểm còn chờ. Không gọi model để diễn đạt lại, không thêm một bộ form mới.
- Xác nhận đã chấp nhận vẫn có hiệu lực khi sửa kg/liên hệ hoặc xác nhận điểm khác. Địa chỉ, tọa độ, loại/thứ tự điểm và receipt phải còn khớp; đổi địa điểm hoặc bỏ receipt cần xác nhận lại.
- WPF trình bày một thẻ đề xuất và một thẻ cho mỗi điểm của cùng proposal, tại vị trí xuất hiện đầu tiên. Hội thoại cũ có nhiều bộ thẻ được gộp khi hiển thị; không xóa hàng lịch sử/audit trong database.
- WPF nhận biết version/fingerprint/payload mới kể cả trạng thái vẫn Pending, và phân biệt khóa thao tác map theo phiên bản thẻ.
- Giữ kiểm receipt thật, điểm đích, actor/quyền, version/fingerprint, transaction và replay. Xác nhận vị trí không tự tạo nháp; tạo nháp vẫn cần thao tác xác nhận riêng.

Code chính: [backend cards](../src/Backend/Logistics.Infrastructure/AiAssistant/AiAssistantService.Cards.cs), [WPF timeline](../src/Frontend/Logistics.Admin.Wpf/ViewModels/AiAssistantViewModel.cs).

## Kiểm chứng

- Build toàn solution Release: **0 warning, 0 error**.
- Nhóm integration AI: 237 pass trong lượt đầy đủ; một test đếm tổng database bị nhiễu bởi test chạy song song. Đã đổi sang kiểm customer/proposal thuộc fixture riêng, thêm kiểm không có draft command và chạy lại: 1 pass. Tổng 238 ca của nhóm đã có kết quả pass, không cộng trùng lượt chạy.
- WPF toàn bộ: **545 pass, 4 skip** (các preview opt-in khác).
- Render WPF thêm: **3 pass**, gồm ca mới xác nhận ba điểm lần lượt, giữ đúng bốn thẻ (ba vị trí + một đề xuất), badge đổi từng điểm và không thêm form. Các ca render có trùng bộ WPF, không cộng như test độc lập.
- Test backend kiểm ba điểm, tải lại, replay không tăng version/gọi model, stale confirmation bị từ chối, giữ explicit confirmation tạo một nháp; sửa kg giữ xác nhận và đổi địa chỉ yêu cầu xác nhận lại.
- Test WPF kiểm gộp các bản trùng lịch sử và nhận payload mới khi trạng thái không đổi. Đã xem ảnh render ba badge **Đã xác nhận**; ảnh nằm trong `.artifacts/volume-validation/resume-ui/Ai/location-cards-confirmed.png`.
- `git diff --check` sạch.

Lệnh dùng runner cục bộ `.artifacts/Run-WeightOnly.ps1`: `Build -Output location-cards`, `TestCards -Output location-cards`, `Test -Output location-cards -Filter 'FullyQualifiedName~Logistics.Admin.Wpf.Tests'`, `Ui -Output location-cards -Surface Ai`; sau sửa test song song chạy lại `TestCards` với filter tên test bị ảnh hưởng.

Môi trường Testing được xóa biến môi trường và dùng profile trống; fake model/HTTP, không đọc User Secrets/.env/credential thật. Chỉ dùng cluster test đã xác minh `log36_ai_weight_only`, user `log36_test`, loopback 55436, data directory thuộc task; không dùng database ứng dụng, không có migration. Cluster test được tắt sau kiểm tra.

## Kiểm lại khi chạy bản mới

Khởi động lại backend và WPF bằng quy trình phát triển hiện có để nạp bản sửa (build kiểm thử ở output riêng không tự thay tiến trình đang chạy). Soạn yêu cầu có hai điểm lấy/một điểm giao; xác nhận từng điểm trên map. Chỉ có một bộ thẻ, điểm đã chọn chuyển **Đã xác nhận**, điểm khác còn **Chờ bạn**. Tải lại hội thoại vẫn giữ trạng thái đó. Tạo nháp chỉ diễn ra khi chủ động xác nhận riêng.
