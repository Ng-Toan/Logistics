using System.Configuration;
using System.Data;
using System.Windows;
using Logistics.Admin.Wpf.Services;
using Logistics.Admin.Wpf.ViewModels;
using Logistics.Admin.Wpf.Views.Authentication;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Logistics.Admin.Wpf.Views.Tracking;

namespace Logistics.Admin.Wpf
{
    /// <summary>
    /// Interaction logic for App.xaml
    /// </summary>
    public partial class App : Application
    {
        private ServiceProvider? _serviceProvider;

        public static IServiceProvider Services =>
            ((App)Current)._serviceProvider
            ?? throw new InvalidOperationException("Application services have not been initialized.");

        protected override void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);

            var configuration = new ConfigurationBuilder()
                .SetBasePath(AppContext.BaseDirectory)
                .AddJsonFile("appsettings.json", optional: false)
                .Build();

            var apiBaseUrl = configuration["Api:BaseUrl"];
            if (!Uri.TryCreate(apiBaseUrl, UriKind.Absolute, out var baseAddress))
            {
                MessageBox.Show("Cấu hình Api:BaseUrl không hợp lệ.", "Không thể khởi động", MessageBoxButton.OK, MessageBoxImage.Error);
                Shutdown(1);
                return;
            }

            var services = new ServiceCollection();
            services.AddSingleton<IConfiguration>(configuration);
            services.AddSingleton<IAuthenticationSession, AuthenticationSession>();
            services.AddSingleton<RealtimeTrackingClient>();
            services.AddSingleton<IUserPreferences, RegistryUserPreferences>();
            services.AddHttpClient<IAuthenticationApiClient, AuthenticationApiClient>(client =>
            {
                client.BaseAddress = baseAddress;
                client.Timeout = TimeSpan.FromSeconds(20);
            });
            services.AddTransient<LoginViewModel>();
            services.AddTransient<ChangeTemporaryPasswordViewModel>();
            services.AddTransient<ChangePasswordViewModel>();
            services.AddTransient<LoginWindow>();
            services.AddTransient<ChangeTemporaryPasswordWindow>();
            services.AddTransient<ChangePasswordWindow>();
            services.AddTransient<MainWindow>();
            services.AddTransient<TrackingView>();

            _serviceProvider = services.BuildServiceProvider();
            var loginWindow = _serviceProvider.GetRequiredService<LoginWindow>();
            MainWindow = loginWindow;
            loginWindow.Show();
        }

        protected override void OnExit(ExitEventArgs e)
        {
            _serviceProvider?.DisposeAsync().AsTask().GetAwaiter().GetResult();
            base.OnExit(e);
        }
    }

}
