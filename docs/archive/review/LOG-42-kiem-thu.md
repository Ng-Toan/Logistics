# LOG-42 — Cấu hình hệ thống

## Phạm vi

- Thay màn Settings demo bằng bốn tab: công ty/chứng từ; GPS/theo dõi; thương mại/tài khoản; thông tin hệ thống chỉ đọc.
- GET/PUT `/api/settings` và GET `/api/settings/info` chỉ dành cho Admin có access token đầy đủ. Không cho Driver, Staff hoặc token đổi mật khẩu truy cập.
- GET `/api/settings/defaults` chỉ trả danh sách trường mặc định cho form Admin/Staff, không trả cấu hình bảo mật.
- Bảng `system_settings` có một dòng (`id=1`), dữ liệu JSONB, phiên bản optimistic concurrency và thời điểm cập nhật. Cập nhật và audit cùng một lần SaveChanges/transaction; audit chỉ chứa tên trường thay đổi và phiên bản, không chứa logo hay secret.
- Reader dùng cache tối đa 30 giây; lưu thành công xóa cache trong instance hiện tại. Các instance khác cập nhật khi cache hết hạn. Lỗi đọc dùng mặc định an toàn cho nghiệp vụ; màn Admin không giả báo đã tải/lưu thành công.
- Logo PNG/JPG tối đa 512 KiB, kiểm tra magic bytes, giải mã ảnh và giới hạn kích thước. Không lưu/đọc đường dẫn ảnh ngoài do client cung cấp.
- Email khách hàng và email công ty khi lưu cần ít nhất 5 ký tự trước `@`, đồng bộ WPF/API với giới hạn đã có ở tài xế. Email công ty vẫn được để trống. Cấu hình cũ có email ngắn vẫn đọc được để sửa; không tự thay dữ liệu database. Tạo/cập nhật khách hàng chặn email ngắn trước khi ghi hoặc gửi mail.
- Tên/địa chỉ/thông tin liên hệ/logo/ghi chú đi vào mẫu báo giá. `quotations.document_branding` chụp thông tin công ty lúc tạo báo giá; bản cũ NULL dùng mẫu mặc định tương thích, không lấy cấu hình hiện tại để sửa chứng từ lịch sử.
- Hợp đồng mới được điền sẵn bên cung cấp/điều khoản mẫu; thông tin người dùng đã nhập không bị ghi đè. Tỷ lệ cọc, email và logo được chụp vào hợp đồng mới. Bản thay thế giữ giá tiếp tục dùng snapshot cũ.
- Tham số GPS được nối vào server chống gửi sớm, phản hồi GPS journey, sender và bán kính gợi ý Driver Web, cảnh báo/Dashboard và worker dọn lịch sử. Gợi ý gần điểm không tự ghi nhận đến nơi.
- Chu kỳ làm mới Dashboard/Thông báo đọc từ server và dừng khi rời màn hình.
- Ngưỡng đăng nhập sai/thời gian khóa áp dụng cho lần khóa mới; hạn mật khẩu tạm và token email áp dụng khi cấp mới, không gia hạn giá trị đã cấp. Staff đã merge trong commit `0963387`, nên mật khẩu tạm Staff dùng cùng cấu hình.
- Tab thông tin chỉ trả các nhãn được cho phép, không trả key/password/connection string. “Đã cấu hình” thể hiện cấu hình phù hợp, không phải kết quả gọi thử dịch vụ bên ngoài.
- Giao diện bốn tab dùng thẻ trắng, nền xám nhạt, nút phụ trắng và nút lưu xanh. Lỗi hiển thị ngay dưới trường và đánh dấu tab; không cho lưu hoặc xem mẫu khi dữ liệu chưa hợp lệ. Chưa thay đổi dữ liệu thì nút lưu cũng không bật. Tab thông tin chỉ có Tải lại.
- Khôi phục mặc định chỉ đặt lại nội dung tab đang mở, có xác nhận; phải bấm Lưu thay đổi mới ghi cấu hình. Tải lại hỏi xác nhận nếu còn nội dung chưa lưu. Xung đột phiên bản giữ nội dung đang nhập và yêu cầu tải lại.
- POST `/api/settings/preview/quotation-html` và `/api/settings/preview/contract-pdf` chỉ dành cho Admin. Xem mẫu bằng dữ liệu đang nhập, dùng cùng validation và mẫu chứng từ thật nhưng khách hàng/số liệu giả lập; ghi rõ không có giá trị phát hành/ký kết. Không lưu cấu hình, không tạo báo giá/hợp đồng và không gửi email. File tạm mở bằng trình đọc mặc định; HTML chặn script và tài nguyên ngoài bằng CSP.

## Migration và giới hạn xác minh

Migration mới: `database/migrations/20261218_120000_LOG_42_system_settings.sql`.

Không sửa SQL đã phát hành. Hai test migration đã chạy thành công trên PostgreSQL 18 tạm riêng: bootstrap mới, nâng cấp có báo giá lịch sử, singleton, kiểm tra version và audit. Dữ liệu báo giá lịch sử được giữ nguyên.

`SystemSettingsPostgreSqlTests` chỉ chạy trong môi trường test riêng qua `LOGISTICS_DBUP_TEST_DATABASE` trỏ tới database `test_dbup_*`; không trỏ biến này vào database ứng dụng. Kiểm thử trên app thật yêu cầu áp dụng migration bằng quy trình deployment hiện có trước khi khởi chạy bản mới.

Sau khi người dùng cho phép sao lưu và nâng cấp: đã sao lưu database app bằng `pg_dump` dạng custom, phục hồi vào PostgreSQL tạm và thử đủ 8 migration còn thiếu (3 LOG-37, 4 LOG-39, 1 LOG-42). Số lượng bản ghi ở 12 bảng đối chiếu giữ nguyên; digest toàn bộ nội dung báo giá (loại trừ cột mới) và hợp đồng trước/sau khớp nhau.

Đã áp dụng đúng cùng 8 migration vào database app local bằng runner chính thức. Lịch sử vẫn Managed, không còn migration chờ chạy. Kiểm tra chỉ đọc sau nâng cấp: Settings phiên bản 1 tải được và hợp lệ; EF truy vấn báo giá/hợp đồng/chuyến thành công. Không chỉnh sửa hoặc ghi giả lịch sử migration. Bản sao lưu và log xác minh được giữ trong `.artifacts/log42/` cùng các log nâng cấp `.artifacts/log42-*.log`, không commit dữ liệu sao lưu. Build Debug thành công để chạy API/Admin WPF mới.

## Kết quả kiểm thử local

- Build Release thành công.
- Lượt điều chỉnh hai phần mặc định xếp dọc: 42 Unit + 20 Integration + 35 WPF đạt; 2 test PostgreSQL bỏ qua. Kiểm tra vị trí ký tự đầu cách góc trên/trái một khoảng nhỏ, văn bản dài tự xuống dòng và điều khoản nằm dưới ghi chú ở hai kích thước cửa sổ. Nhãn trạng thái API đổi thành “Đã cấu hình”; nội dung tab không kế thừa màu xanh và chữ đậm từ tiêu đề tab đang chọn. Log trong `.artifacts/log42-vertical-layout.log`.
- Lượt sửa giới hạn email: 171 Unit + 77 Integration + 91 WPF đạt, 47 Integration bỏ qua do không có database test riêng. Đã kiểm tra email 1/3/4 ký tự bị chặn, 5 ký tự được nhận, form tạo/cập nhật không gọi API khi email ngắn, API không phát sinh ghi/gửi email, cấu hình cũ mở được để sửa. Kết quả nằm trong `.artifacts/log42/email-validation*`.
- Sau khi điều chỉnh giao diện theo ảnh: 39 test validation, 19 test API/xem trước và 32 test WPF đạt; 2 test PostgreSQL bỏ qua ở lượt này vì không dùng database. Hai test PostgreSQL đã đạt ở lượt riêng nêu trên. Test mới có kiểm tra PDF thực mở đọc được, phân quyền, ảnh hỏng/quá giới hạn, xem trước không ghi dữ liệu, mặc định theo tab, hủy thao tác, số thập phân Việt Nam và bố cục 900×650 / 1280×800. Ảnh chụp bốn tab lưu tại `.artifacts/log42/settings-v2-tab*-*.png`.
- Build Debug cuối sau sửa giao diện bị khóa DLL bởi API đang chạy (`MSB3021/MSB3027`), không dừng tiến trình của người dùng. Trước khi test FE mới: dừng API, build lại solution và khởi chạy lại API + Admin WPF. Không cần migration thêm cho thay đổi giao diện/xem trước.
- Các số liệu toàn bộ suite dưới đây thuộc lượt kiểm thử nền trước thay đổi bố cục/xem trước; không cộng trùng với lượt kiểm thử tập trung ở trên.
- UnitTests: 972 đạt.
- IntegrationTests: 763 đạt, 433 bỏ qua ở lượt không dùng PostgreSQL; hai test PostgreSQL LOG-42 sau đó chạy riêng trên database tạm và đều đạt.
- ArchitectureTests: 1 đạt.
- Admin WPF: 1.031 đạt + 3 bỏ qua ở nhóm còn lại; 13 test bố cục báo giá đạt ở tiến trình riêng. Chạy chung một testhost gặp lỗi WPF UI Automation `DataGridItemAutomationPeer(item=null)`; không coi kết quả chạy chung đó là đạt.
- Workflow Windows chạy nhóm bố cục báo giá trong testhost riêng; không bỏ test khỏi CI. Test click bố cục dùng routed event đồng bộ, không yêu cầu callback UI Automation để kiểm tra hình học cửa sổ.
- JavaScript GPS/simulation/Driver UI: 59 đạt, bao gồm chu kỳ GPS và bán kính cấu hình.
- Git diff whitespace check đạt. Báo cáo và ảnh kiểm thử nằm trong `.artifacts/log42/`, được Git bỏ qua.
- Những cảnh báo NuGet về package đang có sẵn vẫn còn; không nâng cấp dependency trong task này.

## Kiểm tra thủ công (migration local đã áp dụng)

1. Đăng nhập Admin, vào Cấu hình hệ thống; kiểm tra bốn tab tải dữ liệu thật và lưu/tải lại giữ đúng giá trị. Tab thông tin không có thao tác lưu.
2. Kiểm tra tên/địa chỉ chỉ có số, email/điện thoại/MST sai, các giá trị ngoài khoảng; chu kỳ GPS 60 giây + ngưỡng cũ 90 giây phải bị chặn. 60/180 phải hợp lệ.
3. Đổi logo PNG/JPG hợp lệ; thử sai loại, file giả và quá 512 KiB; thử dùng lại logo mặc định.
4. Mở cùng cấu hình ở hai phiên Admin, lưu phiên một rồi lưu phiên hai: phiên hai phải bị chặn, giữ nội dung nhập để đối chiếu và yêu cầu tải lại.
5. Tạo báo giá/hợp đồng mới: thông tin công ty, điều khoản mẫu, hạn báo giá và tỷ lệ cọc dùng cấu hình đã lưu. Mở lại tài liệu cũ: nội dung, cọc và file đã xuất không thay đổi.
6. Thay chu kỳ GPS/bán kính/ngưỡng cũ trong giới hạn; kiểm tra Driver nhận tham số, chỉ có một luồng gửi, server vẫn chặn gửi sớm và cảnh báo dùng đúng ngưỡng. Giảm retention chỉ thử trong môi trường test vì worker có thể xóa mẫu cũ đủ điều kiện.
7. Kiểm tra Dashboard/Thông báo tự làm mới theo chu kỳ mới, chuyển trang không tiếp tục gọi nền. Kiểm tra khóa đăng nhập và hạn token/mật khẩu cấp mới.
8. Đăng nhập Staff/Driver hoặc gọi API không token: không đọc/ghi cấu hình Admin. Kiểm tra tab trạng thái và phản hồi API không xuất hiện secret.
9. Thay thông tin công ty rồi bấm Xem báo giá / Xem hợp đồng trước khi lưu: mẫu phải dùng dữ liệu đang nhập và không thay đổi cấu hình đã lưu. Khôi phục mặc định ở tab GPS phải giữ thông tin công ty đang nhập; hủy xác nhận phải giữ cả bản nháp. Tab thông tin chỉ hiển thị Tải lại.

Chưa commit/push trong phiên triển khai này.
