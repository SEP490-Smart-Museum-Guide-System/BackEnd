# Hướng dẫn FE: Mua gói dịch vụ số (kể cả đoàn tùy chỉnh số lượng)

Base URL: `/api/commerce`. Tất cả endpoint bên dưới (trừ danh sách gói) cần header `Authorization: Bearer <token>`.

## Luồng tổng quan

1. `GET /museums/{museumId}/products` – lấy danh sách gói (public).
2. Nếu có gói đúng số lượng đoàn → đặt đơn bình thường.
   Nếu **không có gói phù hợp** → đặt đơn với `customSeats`.
3. `POST /orders` – tạo đơn.
4. Thanh toán: `POST /orders/{orderId}/payments/wallet` hoặc `POST /orders/{orderId}/payments/sepay`.
5. Sau khi đơn `paid`: `POST /orders/{orderId}/group-key` – lấy key chia cho các thành viên.
6. Thành viên: `POST /passes/redeem` với key.

## 1. Tạo đơn

`POST /api/commerce/orders`

```json
{
  "checkoutRequestId": "3f2b8c1e-6a4d-4c0e-9d7a-1b2c3d4e5f60",
  "productId": 12,
  "visitDate": "2026-12-20",
  "customSeats": 25,
  "buyerName": "Nguyễn Văn A",
  "buyerDetails": { "email": "a@example.com", "phone": "0900000000" },
  "voucherId": null
}
```

| Trường | Bắt buộc | Ghi chú |
|---|---|---|
| `checkoutRequestId` | Có | GUID mới cho mỗi lần checkout; gửi lại cùng GUID + cùng nội dung sẽ trả lại đơn cũ (idempotent). Cùng GUID khác nội dung → 409. |
| `productId` | Có | Gói số đang mở bán. |
| `visitDate` | Có | Từ hôm nay đến tối đa 1 năm tới (giờ VN). |
| `customSeats` | Không | 1–1000. **Chỉ dùng khi không có gói phù hợp.** Bỏ trống = dùng đúng `seats` của gói. |
| `buyerName`, `buyerDetails` | Có | Thông tin hóa đơn. |
| `voucherId` | Không | Giảm giá áp dụng lên số tiền đã tính. |

### Cách tính giá khi có `customSeats`

```
đơn giá/người = product.price / product.seats
amount        = round(đơn giá/người × customSeats)
```

Ví dụ gói 10 người giá 1.000.000 → đoàn 25 người = 2.500.000.
FE nên hiển thị giá tạm tính theo công thức này, nhưng **luôn lấy `amount` trong response làm giá cuối**.

Response (`201`): `id, museumId, productName, productKind, amount, currency, seats, validityHours, visitDate, resourceIds, buyerName, buyerDetails, status ("pending"), createdAt, paidAt, expiresAt`.

### Lỗi thường gặp

| HTTP | Nguyên nhân |
|---|---|
| 400 | `customSeats` ngoài 1–1000, thiếu `checkoutRequestId`, ngày tham quan không hợp lệ, hoặc `customSeats` dùng cho đơn không hỗ trợ (vé lẻ / gói đi kèm vé). |
| 404 | Sản phẩm không được mở bán. |
| 409 | Đã có đơn **đã thanh toán** cùng gói + cùng ngày tham quan; hoặc thời hạn gói cho ngày đã chọn đã hết; hoặc `checkoutRequestId` trùng nội dung khác. |

Body lỗi dùng response envelope chung của dự án (đọc `message`).

## 2. Thanh toán

- Ví: `POST /orders/{orderId}/payments/wallet` – trừ ví, đơn thành `paid` ngay nếu đủ tiền.
- SePay: `POST /orders/{orderId}/payments/sepay` → trả `bank, accountNumber, accountHolder, transferContent, qrUrl, amount, paidFromWallet`. Hiển thị QR / thông tin chuyển khoản, sau đó **poll** `GET /orders/me` (hoặc xem đơn) đến khi `status == "paid"`. Xác nhận qua webhook nên có thể trễ vài giây.
- Hủy đơn chưa trả: `POST /orders/{orderId}/cancel`.

## 3. Hiệu lực của gói

- Người mua nhận pass ngay khi đơn `paid`.
- Pass **có hiệu lực từ 00:00 ngày `visitDate`** (giờ VN) và hết hạn sau `validityHours` tính từ đó. Nếu `visitDate` là hôm nay thì dùng được ngay.
- Chưa tới ngày tham quan: FE hiển thị "Có hiệu lực từ dd/MM/yyyy", không cho xem nội dung premium.
- Xem pass của mình: `GET /passes/me` (có `claimedAt`, `expiresAt`, `isValid`).

## 4. Key cho thành viên còn lại

1. Người mua gọi `POST /orders/{orderId}/group-key` → `{ "key": "<64 ký tự>", "remainingClaims": 24 }`.
   `remainingClaims = seats - số pass đã cấp` (người mua đã chiếm 1 chỗ nên đoàn 25 người còn 24 lượt).
2. Người mua chia sẻ key (copy/QR) cho thành viên.
3. Thành viên đăng nhập rồi gọi `POST /passes/redeem`:

```json
{ "key": "<đúng 64 ký tự>" }
```

Lỗi: `404` key không hợp lệ; `409` key đã hết lượt / gói chưa thanh toán, đã hủy hoặc hết hạn; `403` pass của chính user đã hết hạn.

## Gợi ý UI

- Trên màn chọn gói thêm lựa chọn "Không có gói phù hợp? Nhập số lượng khách" (input số nguyên 1–1000) → hiện giá tạm tính.
- Sinh `checkoutRequestId` mới (`crypto.randomUUID()`) mỗi lần mở form; giữ nguyên khi người dùng bấm lại để tránh tạo đơn trùng.
- Bắt lỗi 409 "đã đặt gói này cho ngày đã chọn" và hướng người dùng sang đơn cũ.
