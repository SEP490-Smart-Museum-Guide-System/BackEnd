# Hướng dẫn FE kết nối quyền hiện vật theo gói dịch vụ

## Tình trạng kết nối

Không cần đổi địa chỉ API, đăng nhập hay tạo luồng kết nối mới. FE đang gọi đúng các endpoint quét QR và nội dung đã xuất bản. Thành viên FE cần rà soát cách hiển thị theo payload mới sau khi backend được cập nhật.

Backend quyết định quyền truy cập. Hiện vật không nằm trong gói dịch vụ mở toàn bộ; hiện vật thuộc gói trả phí chỉ mở ảnh và mô tả chữ cho khách chưa có quyền mua gói.

## Luồng quét QR

### Tra cứu hiện vật

GET /api/artifacts/scan/{qrCode}

Endpoint công khai. Nếu người dùng đã đăng nhập, gửi access token hiện tại để backend nhận diện quyền gói.

Hiện vật không gắn Commerce Resource hoặc có mức free được xem đầy đủ. Để hiện vật thuộc gói trả phí, cấu hình Commerce Resource ở mức premium và đưa resource đó vào gói dịch vụ.

Khi khách chưa mua gói, phản hồi hiện vật tính phí có dạng:

    {
      "data": {
        "id": 42,
        "accessLevel": "premium",
        "model3D": null,
        "media": [
          {
            "id": 7,
            "mediaType": "image",
            "fileUrl": "/api/artifacts/42/media/7/file"
          }
        ],
        "contents": [
          {
            "languageCode": "vi",
            "title": "Bình gốm cổ",
            "description": "Mô tả hiện vật bằng văn bản.",
            "narrationText": "Lời thuyết minh dạng chữ.",
            "audioUrl": null
          }
        ]
      }
    }

Hiển thị ảnh có mediaType = image và văn bản trong contents. Chỉ hiển thị 3D khi model3D khác null; chỉ hiện audio khi backend cấp audioUrl. Hiện vật free có thể dùng TTS từ văn bản; không tự tạo audio local cho hiện vật trả phí khi backend ẩn audioUrl.

## Các API hiện có

- Nội dung đã xuất bản: GET /api/artifacts/{artifactId}/contents/published?languageCode=vi
- Danh sách ảnh: GET /api/artifacts/{artifactId}/media?mediaType=image
- Tệp ảnh: GET /api/artifacts/{artifactId}/media/{mediaId}/file
- Metadata mô hình 3D: GET /api/artifacts/{artifactId}/model-3d
- Tệp mô hình 3D: GET /api/artifacts/{artifactId}/model-3d/file
- Audio: GET /api/artifacts/{artifactId}/media/{mediaId}/playback-url

Tiếp tục dùng base URL, service API và cơ chế token đang có. Media URL tương đối cần được ghép bằng helper hiện tại của FE.

## Quy tắc giao diện

| Trạng thái quyền | Ảnh | Mô tả chữ | Audio | Mô hình 3D |
|---|---|---|---|---|
| Hiện vật không thuộc gói dịch vụ | Hiển thị | Hiển thị | Hiển thị nếu có | Hiển thị nếu có |
| Hiện vật thuộc gói trả phí, chưa có quyền | Hiển thị | Hiển thị | Ẩn/khóa | Ẩn/khóa |
| Hiện vật thuộc gói trả phí, có quyền | Hiển thị | Hiển thị | Hiển thị nếu có | Hiển thị nếu có |

Không suy ra quyền xem ảnh/văn bản chỉ từ accessLevel. Nếu endpoint audio hoặc 3D trả 403, giữ nội dung ảnh/văn bản trên màn hình và hiển thị trạng thái cần gói cho riêng tính năng đó. Không lấy URL audio/3D từ cache hoặc object cũ để bỏ qua phản hồi backend.

## Các điểm FE cần rà soát

1. Bỏ điều kiện chặn toàn bộ nội dung khi accessLevel là premium.
2. Tải và hiển thị description/title dù hiện vật tính phí.
3. Lọc media theo mediaType = image cho phần ảnh.
4. Chỉ mở audio/3D theo quyền backend; hiện vật free có thể dùng TTS từ văn bản, còn hiện vật trong gói trả phí không được tạo audio local khi audioUrl bị ẩn.
5. Xóa cache nội dung cũ hoặc không dùng lại URL audio/3D đã lưu từ lần tải trước.
6. Không thay đổi route QR, ApiConfig.baseUrl hoặc cơ chế token.

## Vị trí mã nguồn FE đang dùng

- Mobile QR: smgs_mobile/lib/services/artifact_scan_service.dart
- Mobile nội dung/chi tiết hiện vật: smgs_mobile/lib/services/discovery_api_service.dart và smgs_mobile/lib/screens/artifact/artifact_detail_screen.dart
- Web QR: smgs_web/src/services/artifactApi.js
- Web nội dung xuất bản: smgs_web/src/services/contentSubmissionApi.js

Sau khi backend được triển khai, thành viên FE chỉ cần điều chỉnh giao diện theo phản hồi API và rà soát cache. Không cần kết nối lại endpoint.

