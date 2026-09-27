\# Git Workflow — Logistics V2



\## Các nhánh chính



\- `main`: phiên bản ổn định.

\- `develop`: phiên bản đang phát triển chung.

\- `feature/\*`: phát triển chức năng.

\- `fix/\*`: sửa lỗi.

\- `docs/\*`: cập nhật tài liệu.

\- `chore/\*`: cấu hình công cụ và hạ tầng.



\## Quy trình thực hiện task



1\. Chuyển về `develop`.

2\. Cập nhật code mới nhất từ GitHub.

3\. Tạo branch riêng cho task.

4\. Viết code và kiểm tra.

5\. Commit theo Conventional Commits.

6\. Push branch lên GitHub.

7\. Mở Pull Request vào `develop`.

8\. Review và merge khi đạt yêu cầu.



\## Quy tắc



\- Không code trực tiếp trên `main`.

\- Không code trực tiếp trên `develop`.

\- Mỗi task sử dụng một branch.

\- Một branch có thể có nhiều commit và nhiều lần push.

\- Pull Request phải được kiểm tra trước khi merge.

\- Không commit password, token hoặc secret.

