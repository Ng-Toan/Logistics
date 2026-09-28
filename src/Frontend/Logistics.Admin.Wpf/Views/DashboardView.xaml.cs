using System.Windows.Controls;
using Logistics.Admin.Wpf.ViewModels;

namespace Logistics.Admin.Wpf.Views
{
    public partial class DashboardView : UserControl
    {
        public DashboardView()
        {
            InitializeComponent();

            DataContext = new DashboardViewModel();
        }
    }
}