# Hướng dẫn database và migration

Áp dụng cho `database/`, đặc biệt `database/migrations/`, xuyên suốt các task.
Quy ước dưới đây áp dụng cho migration mới; giữ nguyên tên migration legacy.

## Tên và vị trí migration mới

- Tên bắt buộc: `yyyyMMdd_HHmmss_<MaTask>_<mo_ta_ngan>.sql`.
- Dùng mã task/Jira thực tế theo quy ước team; không dùng `LOGxx` hoặc `LOGyy`
  làm mã thật. Nếu mã LOG và mã Jira KAN khác nhau mà chưa rõ mã nào dùng để
  đặt tên, hỏi trước khi tạo file; không tự suy đoán.
- Chỉ migration chính thức được đặt trong `database/migrations/`.
  Seed, fixture và SQL kiểm tra phải đặt riêng, ngoài thư mục này.
- Mỗi timestamp chỉ dùng cho một migration trên toàn repo. Trước khi tạo phải
  kiểm tra trùng; CI/runner cũng phải kiểm tra. Nếu trùng, chỉ được đổi timestamp
  của file chưa phát hành. Không đổi tên file đã phát hành để giải quyết trùng.

## Transaction và tính bất biến

- Không viết `BEGIN`/`COMMIT` trong migration mới vì runner quản lý transaction.
  Lệnh cần chạy ngoài transaction phải được xử lý riêng theo cơ chế runner;
  không tự thêm transaction hoặc tự suy diễn cơ chế chạy.
- Migration đã áp dụng vào database dùng chung phải giữ nguyên tên và nội dung.
  Mọi sửa đổi phải được thực hiện bằng migration mới.
- Giữ nguyên tên migration legacy; không đổi tên hoặc sửa migration cũ chỉ để
  tuân theo quy ước mới.
- Nếu chưa xác định file đã phát hành/áp dụng hay chưa, không tự đổi tên hoặc
  nội dung. Báo rõ cần kiểm tra trạng thái phát hành/áp dụng trước khi xử lý.

## Thứ tự, lịch sử và kiểm chứng

- Migration phụ thuộc phải chạy sau migration nền. Không chỉ dựa vào timestamp:
  trước merge phải kiểm tra thứ tự phụ thuộc và thử trên cả database mới lẫn
  database đang có bằng môi trường test riêng. Không tự chạy vào database chung.
- Nếu migration mới nằm trước mốc đã phát hành, runner phải dừng để xử lý;
  không âm thầm chèn migration vào lịch sử đã phát hành.
- Quy ước này không tự cấp quyền chạy SQL/migration, thay đổi runner/CI hoặc
  sửa migration hiện có. Tuân thủ phạm vi và quyền đã được cho phép của từng task.
