using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;

namespace Logistics.Admin.Wpf.Views.Suppliers
{
    public partial class SupplierView : UserControl
    {
        public ObservableCollection<SupplierItem> SupplierItems { get; }
            = new();

        private ICollectionView? _view;

        private SupplierItem? _editing;


        public SupplierView()
        {
            InitializeComponent();

            DataContext = this;


            SupplierItems.Add(
                new SupplierItem(
                    "NCC001",
                    "Công ty An Phát",
                    "0909000001",
                    "anphat@example.com",
                    "Đang hợp tác"));


            SupplierItems.Add(
                new SupplierItem(
                    "NCC002",
                    "Minh Thành Trading",
                    "0909000002",
                    "minhthanh@example.com",
                    "Đang hợp tác"));


            SupplierItems.Add(
                new SupplierItem(
                    "NCC003",
                    "Tân Khang",
                    "0909000003",
                    "tankhang@example.com",
                    "Tạm ngưng"));


            _view =
                CollectionViewSource
                    .GetDefaultView(SupplierItems);

            _view.Filter = FilterItem;
        }


        private bool FilterItem(object obj)
        {
            if (obj is not SupplierItem item)
                return false;


            string keyword =
                (SearchBox?.Text ?? "")
                .Trim()
                .ToLowerInvariant();


            string status =
                (StatusFilter?.SelectedItem
                    as ComboBoxItem)?
                    .Content?
                    .ToString()
                ?? "Tất cả trạng thái";


            bool matchKeyword =
                string.IsNullOrWhiteSpace(keyword)

                || item.Code
                    .ToLowerInvariant()
                    .Contains(keyword)

                || item.Name
                    .ToLowerInvariant()
                    .Contains(keyword)

                || item.Phone
                    .Contains(keyword)

                || item.Email
                    .ToLowerInvariant()
                    .Contains(keyword);


            bool matchStatus =
                status == "Tất cả trạng thái"
                || item.Status == status;


            return matchKeyword
                   && matchStatus;
        }


        private void RefreshFilter()
        {
            _view?.Refresh();
        }


        private void SearchBox_TextChanged(
            object sender,
            TextChangedEventArgs e)
        {
            RefreshFilter();
        }


        private void StatusFilter_SelectionChanged(
            object sender,
            SelectionChangedEventArgs e)
        {
            RefreshFilter();
        }


        private void AddSupplier_Click(
            object sender,
            RoutedEventArgs e)
        {
            _editing = null;

            NameBox.Text = "";
            PhoneBox.Text = "";
            EmailBox.Text = "";

            StatusBox.SelectedIndex = 0;

            EditPanel.Visibility =
                Visibility.Visible;
        }


        private void EditSupplier_Click(
            object sender,
            RoutedEventArgs e)
        {
            _editing =
                (sender as FrameworkElement)?
                .Tag
                as SupplierItem;


            if (_editing == null)
                return;


            NameBox.Text =
                _editing.Name;

            PhoneBox.Text =
                _editing.Phone;

            EmailBox.Text =
                _editing.Email;


            StatusBox.SelectedIndex =
                _editing.Status == "Đang hợp tác"
                    ? 0
                    : 1;


            EditPanel.Visibility =
                Visibility.Visible;
        }


        private void SaveSupplier_Click(
            object sender,
            RoutedEventArgs e)
        {
            if (string.IsNullOrWhiteSpace(
                    NameBox.Text)
                ||
                string.IsNullOrWhiteSpace(
                    PhoneBox.Text)
                ||
                string.IsNullOrWhiteSpace(
                    EmailBox.Text))
            {
                MessageBox.Show(
                    "Vui lòng nhập đầy đủ thông tin.",
                    "Nhà cung cấp");

                return;
            }


            string status =
                (StatusBox.SelectedItem
                    as ComboBoxItem)?
                    .Content?
                    .ToString()
                ?? "Đang hợp tác";


            if (_editing == null)
            {
                string code =
                    $"NCC{SupplierItems.Count + 1:000}";


                SupplierItems.Add(
                    new SupplierItem(
                        code,
                        NameBox.Text.Trim(),
                        PhoneBox.Text.Trim(),
                        EmailBox.Text.Trim(),
                        status));
            }
            else
            {
                _editing.Name =
                    NameBox.Text.Trim();

                _editing.Phone =
                    PhoneBox.Text.Trim();

                _editing.Email =
                    EmailBox.Text.Trim();

                _editing.Status =
                    status;


                SupplierGrid.Items.Refresh();
            }


            EditPanel.Visibility =
                Visibility.Collapsed;


            RefreshFilter();
        }


        private void CancelSupplier_Click(
            object sender,
            RoutedEventArgs e)
        {
            EditPanel.Visibility =
                Visibility.Collapsed;
        }


        private void DeleteSupplier_Click(
            object sender,
            RoutedEventArgs e)
        {
            SupplierItem? item =
                (sender as FrameworkElement)?
                .Tag
                as SupplierItem;


            if (item == null)
                return;


            MessageBoxResult result =
                MessageBox.Show(
                    $"Bạn có muốn xóa {item.Name}?",
                    "Xác nhận",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Question);


            if (result ==
                MessageBoxResult.Yes)
            {
                SupplierItems.Remove(item);
            }
        }


        public class SupplierItem
        {
            public SupplierItem(
                string code,
                string name,
                string phone,
                string email,
                string status)
            {
                Code = code;
                Name = name;
                Phone = phone;
                Email = email;
                Status = status;
            }


            public string Code { get; set; }

            public string Name { get; set; }

            public string Phone { get; set; }

            public string Email { get; set; }

            public string Status { get; set; }
        }
    }
}