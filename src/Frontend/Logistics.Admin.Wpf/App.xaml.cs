using System.Configuration;
using System.Data;
using System.Windows;
using Logistics.Admin.Wpf.Services;
using Logistics.Admin.Wpf.Services.Maps;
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

            // Explicit per-process override for local LOG-25 runs; source JSON stays unchanged.
            var localApi = Environment.GetEnvironmentVariable("LOGISTICS_LOG25_API_BASE_URL");
            var apiBaseUrl = localApi ?? configuration["Api:BaseUrl"];
            if (!Uri.TryCreate(apiBaseUrl, UriKind.Absolute, out var baseAddress))
            {
                MessageBox.Show("Cấu hình Api:BaseUrl không hợp lệ.", "Không thể khởi động", MessageBoxButton.OK, MessageBoxImage.Error);
                Shutdown(1);
                return;
            }
            if (localApi is not null && (!baseAddress.IsLoopback || baseAddress.Scheme != "https"
                || baseAddress.Port != 57252 || baseAddress.AbsolutePath != "/"
                || baseAddress.UserInfo.Length != 0 || baseAddress.Query.Length != 0 || baseAddress.Fragment.Length != 0))
            {
                MessageBox.Show("LOGISTICS_LOG25_API_BASE_URL chỉ nhận HTTPS loopback port 57252, không có path/query/token.", "Không thể khởi động");
                Shutdown(1);
                return;
            }

            if (localApi is not null) configuration["Api:BaseUrl"] = localApi;
            var services = new ServiceCollection();
            services.AddSingleton(_ => MapTileOptions.LoadFromDirectory(AppContext.BaseDirectory));
            services.AddTransient<Views.Maps.MapTestWindow>();
            services.AddTransient<MapTestViewModel>();
            services.AddTransient<IRequestStopLocationPicker, RequestStopLocationPicker>();
            services.AddSingleton<IAuthenticationSession, AuthenticationSession>();
            services.AddHttpClient("AuthenticationRefreshTransport", client =>
            {
                client.BaseAddress = baseAddress;
                client.Timeout = TimeSpan.FromSeconds(20);
            }).RemoveAllLoggers();
            services.AddSingleton(provider => new AuthenticationRefreshCoordinator(
                provider.GetRequiredService<IAuthenticationSession>(),
                new AuthenticationApiClient(provider.GetRequiredService<System.Net.Http.IHttpClientFactory>().CreateClient("AuthenticationRefreshTransport"),
                    provider.GetRequiredService<IAuthenticationSession>()),
                provider.GetRequiredService<Microsoft.Extensions.Logging.ILogger<AuthenticationRefreshCoordinator>>()));
            services.AddTransient<AuthenticatedHttpHandler>();
            services.AddSingleton<IConfiguration>(configuration);
            services.AddSingleton<RealtimeTrackingClient>();
            services.AddSingleton<IUserPreferences, RegistryUserPreferences>();
            services.AddHttpClient<IGeoApiClient, GeoApiClient>(client =>
            {
                client.BaseAddress = baseAddress;
                client.Timeout = TimeSpan.FromSeconds(40);
            }).AddHttpMessageHandler<AuthenticatedHttpHandler>();
            services.AddHttpClient<IGeoRouteSuggestionClient, GeoRouteSuggestionClient>(client =>
            {
                client.BaseAddress = baseAddress;
                client.Timeout = TimeSpan.FromSeconds(70);
            }).AddHttpMessageHandler<AuthenticatedHttpHandler>();
            services.AddHttpClient<IAuthenticationApiClient, AuthenticationApiClient>(client =>
            {
                client.BaseAddress = baseAddress;
                client.Timeout = TimeSpan.FromSeconds(20);
            }).AddHttpMessageHandler<AuthenticatedHttpHandler>();

            services.AddHttpClient<IDriverApiClient, DriverApiClient>(client =>
            {
                client.BaseAddress = baseAddress;
                client.Timeout = TimeSpan.FromSeconds(20);
            }).AddHttpMessageHandler<AuthenticatedHttpHandler>();

            services.AddHttpClient<IWorkScheduleApiClient, WorkScheduleApiClient>(client =>
            {
                client.BaseAddress = baseAddress;
                client.Timeout = TimeSpan.FromSeconds(20);
            }).AddHttpMessageHandler<AuthenticatedHttpHandler>();

            services.AddHttpClient<ICustomerApiClient, CustomerApiClient>(client =>
            {
                client.BaseAddress = baseAddress;
                client.Timeout = TimeSpan.FromSeconds(20);
            }).AddHttpMessageHandler<AuthenticatedHttpHandler>();
            services.AddHttpClient<ITransportRequestApiClient,TransportRequestApiClient>(client =>
            {
                client.BaseAddress = baseAddress;
                client.Timeout = TimeSpan.FromSeconds(20);
            })
            .AddHttpMessageHandler<AuthenticatedHttpHandler>()
            .RemoveAllLoggers();
            services.AddSingleton<RequestReviewCoordinator>();
            services.AddHttpClient<IQuotationApiClient, QuotationApiClient>(client =>
            {
                client.BaseAddress = baseAddress;
                client.Timeout = TimeSpan.FromSeconds(20);
            }).AddHttpMessageHandler<AuthenticatedHttpHandler>().RemoveAllLoggers();
            services.AddTransient<QuotationListViewModel>();
            services.AddHttpClient<IContractApiClient, ContractApiClient>(client =>
            {
                client.BaseAddress = baseAddress;
                client.Timeout = TimeSpan.FromSeconds(60);
            }).AddHttpMessageHandler<AuthenticatedHttpHandler>().RemoveAllLoggers();
            services.AddTransient<ContractListViewModel>();
            services.AddTransient<TransportRequestListViewModel>();
            services.AddTransient<TransportRequestDetailViewModel>();
            services.AddTransient<TransportRequestEditorViewModel>();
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
