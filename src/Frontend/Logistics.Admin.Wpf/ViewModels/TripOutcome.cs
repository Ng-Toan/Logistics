namespace Logistics.Admin.Wpf.ViewModels;
internal static class TripOutcome
{public static string Label(string value)=>value switch{"Full"=>"Giao đủ","Partial"=>"Giao một phần","None"=>"Không giao được",_=>"Chưa xác định"};}
