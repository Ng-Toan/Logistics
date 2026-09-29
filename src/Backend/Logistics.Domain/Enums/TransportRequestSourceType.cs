namespace Logistics.Domain.Enums;

public enum TransportRequestSourceType
{
    Manual = 1,     //Nhập yêu cầu thủ công
    Excel = 2,      //Nhập yêu cầu từ file excel
    FixedForm = 3   //Nhập yêu cầu từ form cố định
}