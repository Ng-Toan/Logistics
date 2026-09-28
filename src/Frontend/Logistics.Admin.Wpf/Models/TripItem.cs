namespace Logistics.Admin.Wpf.Models
{
    public class TripItem
    {
        public string TripCode { get; set; } = string.Empty;

        public string Supplier { get; set; } = string.Empty;

        public string DriverName { get; set; } = string.Empty;

        public string Progress { get; set; } = string.Empty;

        public double ProgressValue { get; set; }

        public string Status { get; set; } = string.Empty;
    }
}