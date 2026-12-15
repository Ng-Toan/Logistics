using System.Windows;
using System.Windows.Media;
using Logistics.Contracts.Customers;

namespace Logistics.Admin.Wpf.Views.Customers;

public partial class CustomerCreatedWindow : Window
{
    public CustomerCreatedWindow(CreateCustomerResponse result)
    {
        InitializeComponent();
        CustomerCodeText.Text = $"Khách hàng {result.Customer.CustomerCode}";
        Title = CustomerCodeText.Text;

        // Creating the customer and delivering the verification email have separate outcomes.
        if (!result.VerificationEmailSent)
        {
            EmailStatusText.Text = "Chưa gửi được email xác minh";
            EmailDescriptionText.Text = "Khách hàng đã được tạo. Bạn có thể gửi lại email xác minh từ danh sách Khách hàng.";
            EmailStatusPanel.Background = (Brush)FindResource("EmailPendingBackground");
            EmailIcon.Stroke = (Brush)FindResource("EmailPendingForeground");
        }
    }

    private void Dismiss_Click(object sender, RoutedEventArgs e) => Close();
}
