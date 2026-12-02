# Hướng dẫn FE: tạo đơn an toàn khi timeout

## Vấn đề và thay đổi

Khi `POST` tạo đơn đã được backend lưu nhưng response bị mất hoặc đến muộn, FE không thể biết chắc đơn đã được tạo hay chưa. Gửi lại request với mã checkout cũ giúp backend trả lại đơn cũ thay vì tạo thêm đơn.

Backend hiện yêu cầu `checkoutRequestId` cho cả hai endpoint tạo đơn:

- `POST /api/commerce/orders`
- `POST /api/commerce/museums/{museumId}/admission-orders`

Thiếu mã hoặc gửi GUID rỗng sẽ bị từ chối. Mỗi cặp người mua + `checkoutRequestId` chỉ gắn với một payload checkout. Gửi lại cùng mã với payload khác sẽ nhận `409 Conflict`.

## Vòng đời của mã checkout ở FE

1. Khi người dùng bắt đầu một lần checkout mới, tạo một GUID mới, ví dụ `crypto.randomUUID()` trên Web hoặc UUID v4 bằng thư viện UUID của ứng dụng.
2. Gắn GUID đó vào request body dưới tên `checkoutRequestId`.
3. Giữ nguyên GUID cùng payload khi retry do timeout, mất mạng hoặc lỗi không rõ request đã tới server chưa.
4. Khi nhận được order thành công, giữ `orderId` để chuyển sang bước thanh toán. Retry thanh toán bằng endpoint payment với `orderId`; không gọi lại endpoint tạo đơn với một mã mới.
5. Chỉ tạo GUID mới khi người dùng chủ động bắt đầu checkout khác, hoặc sửa nội dung checkout để thành một lần mua mới.

Không tạo GUID bên trong hàm gửi HTTP nếu hàm đó được gọi lại khi retry. Hãy tạo ở cấp trạng thái checkout và giữ đến khi có kết quả cuối cùng. Nếu app cần khôi phục checkout sau khi bị đóng, lưu tạm GUID và payload trong trạng thái checkout cục bộ, rồi xóa sau khi đã nhận order hoặc người dùng hủy checkout.

## Ví dụ request

### Mua gói số

```json
{
  "checkoutRequestId": "d2f10278-1d97-4cc5-bcf0-96bd2fd4af16",
  "productId": 12,
  "visitDate": "2026-12-20",
  "buyerName": "Nguyen Van A",
  "buyerDetails": {
    "email": "a@example.com"
  }
}
```

### Mua vé tham quan (có thể kèm gói số)

```json
{
  "checkoutRequestId": "d2f10278-1d97-4cc5-bcf0-96bd2fd4af16",
  "productId": 21,
  "quantity": 2,
  "digitalProductId": 12,
  "visitDate": "2026-12-20",
  "buyerName": "Nguyen Van A",
  "buyerDetails": {
    "email": "a@example.com"
  }
}
```

Với voucher, thêm `voucherId` vào body và giữ nguyên nó khi retry cùng checkout. Các thuộc tính cần gửi vẫn theo DTO/endpoint hiện có; thay đổi mới là `checkoutRequestId` bắt buộc.

## Ví dụ xử lý retry

```text
checkoutRequestId = tạo một lần
payload = dữ liệu checkout + checkoutRequestId

POST endpoint(payload)
  thành công → lưu orderId, mở bước thanh toán
  timeout/lỗi mạng không rõ kết quả → gửi lại đúng payload
  409 → không tự tạo mã mới để retry; hiển thị lỗi xung đột và yêu cầu người dùng tải lại/khởi tạo checkout mới
```

Khi cùng mã và cùng payload được gửi nhiều lần, backend trả lại cùng `orderId`; với đơn có voucher, response cũng trả lại mức giảm voucher của đơn đó. Backend dùng unique index nên hai request đồng thời với cùng mã cũng hội tụ về một đơn.

## Phản hồi và lỗi cần xử lý

- `201`: tạo đơn mới hoặc trả lại đơn đã tạo trước đó cho cùng mã. Đọc `data.id` như `orderId` trong cả hai trường hợp.
- `400`: thiếu `checkoutRequestId`, mã không hợp lệ, hoặc payload không hợp lệ.
- `409`: cùng `checkoutRequestId` đã được dùng cho payload khác, hoặc voucher đã gắn với checkout khác.
- Timeout/lỗi mạng: kết quả không xác định; retry bằng đúng mã và payload cũ. Không suy luận rằng timeout nghĩa là backend chưa tạo đơn.

## Checklist tích hợp FE

- [ ] Gửi `checkoutRequestId` ở cả mua gói số và mua vé.
- [ ] Một lần checkout chỉ tạo một mã; retry dùng lại mã đó.
- [ ] Không tái sử dụng mã khi nội dung đơn thay đổi hoặc người dùng bắt đầu lần mua khác.
- [ ] Sau khi nhận `orderId`, bước thanh toán dùng `orderId` đó.
- [ ] Xử lý `409` như xung đột cần tải lại/khởi tạo checkout mới, không tự retry với mã mới trong nền.
- [ ] Xóa trạng thái checkout cục bộ khi đã hoàn tất hoặc người dùng chủ động hủy.
