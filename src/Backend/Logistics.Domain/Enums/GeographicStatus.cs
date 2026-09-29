namespace Logistics.Domain.Enums;

public enum GeographicStatus
{
    InArea = 1,            //tất cả địa điểm thuộc khu vực phục vụ
    OutsideWarning = 2,    //có địa điểm nằm ngoài TP.HCM, hệ thống cảnh báo 
    Overridden = 3         //Admin đã xác nhận vẫn cho phép vận chuyển 
}