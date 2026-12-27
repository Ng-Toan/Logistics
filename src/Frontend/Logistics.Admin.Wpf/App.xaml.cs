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

            var configuration = ApiClientConfiguration.Load(AppContext.BaseDirectory);

            // LOGISTICS_Api__BaseUrl overrides JSON for local, staging or deployed WPF.
            Uri baseAddress;
            try { baseAddress = ApiClientConfiguration.BaseAddress(configuration); }
            catch (InvalidOperationException)
            {
                MessageBox.Show("Cấu hình Api:BaseUrl không hợp lệ.", "Không thể khởi động", MessageBoxButton.OK, MessageBoxImage.Error);
                Shutdown(1);
                return;
            }
            var services = new ServiceCollection();
            services.AddSingleton(_ => MapTileOptions.LoadFromDirectory(AppContext.BaseDirectory));
            services.AddTransient<Views.Maps.MapTestWindow>();
            services.AddTransient<MapTestViewModel>();
            services.AddTransient<IRequestStopLocationPicker, RequestStopLocationPicker>();
            services.AddSingleton<IAuthenticationSession, AuthenticationSession>();
            services.AddSingleton(new PendingTemplateOrders(
                System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "Logistics", "PendingTemplateOrders"), baseAddress));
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
            services.AddHttpClient<ISystemSettingsApiClient, SystemSettingsApiClient>(client => {client.BaseAddress=baseAddress;client.Timeout=TimeSpan.FromSeconds(20);})
                .AddHttpMessageHandler<AuthenticatedHttpHandler>().RemoveAllLoggers();
            services.AddHttpClient<IDashboardApiClient, DashboardApiClient>(client =>
            {
                client.BaseAddress = baseAddress;
                client.Timeout = TimeSpan.FromSeconds(20);
            }).AddHttpMessageHandler<AuthenticatedHttpHandler>().RemoveAllLoggers();
            services.AddHttpClient<IReportApiClient, ReportApiClient>(client =>
            {
                client.BaseAddress = baseAddress;
                client.Timeout = TimeSpan.FromSeconds(60);
            }).AddHttpMessageHandler<AuthenticatedHttpHandler>().RemoveAllLoggers();
            services.AddHttpClient<INotificationApiClient, NotificationApiClient>(client =>
            {
                client.BaseAddress = baseAddress;
                client.Timeout = TimeSpan.FromSeconds(20);
            }).AddHttpMessageHandler<AuthenticatedHttpHandler>().RemoveAllLoggers();
            services.AddHttpClient<INotificationInboxApiClient, NotificationInboxApiClient>(client =>
            {
                client.BaseAddress = baseAddress;
                client.Timeout = TimeSpan.FromSeconds(20);
            }).AddHttpMessageHandler<AuthenticatedHttpHandler>().RemoveAllLoggers();
            services.AddHttpClient<IAuditLogApiClient, AuditLogApiClient>(client =>
            {
                client.BaseAddress = baseAddress;
                client.Timeout = TimeSpan.FromSeconds(20);
            }).AddHttpMessageHandler<AuthenticatedHttpHandler>().RemoveAllLoggers();
            services.AddHttpClient<IAiAssistantApiClient, AiAssistantApiClient>(client =>
            { client.BaseAddress = baseAddress; client.Timeout = TimeSpan.FromSeconds(150); })
                .AddHttpMessageHandler<AuthenticatedHttpHandler>();
            services.AddSingleton<IConfiguration>(configuration);
            services.AddSingleton(provider => new DashboardLiveServices(
                () => provider.GetRequiredService<MapTileOptions>(),
                () => new DashboardRealtimeClient(new RealtimeTrackingClient(
                    provider.GetRequiredService<IAuthenticationSession>(),
                    provider.GetRequiredService<AuthenticationRefreshCoordinator>(), configuration))));
            services.AddHttpClient<ISimulationMonitoringClient, SimulationMonitoringClient>(client => {client.BaseAddress=baseAddress;client.Timeout=TimeSpan.FromSeconds(30);})
                .AddHttpMessageHandler<AuthenticatedHttpHandler>().RemoveAllLoggers();
            services.AddTransient<SimulationMonitoringView>(sp=>new(sp.GetRequiredService<ISimulationMonitoringClient>(),sp.GetRequiredService<IAuthenticationSession>(),
                sp.GetRequiredService<MapTileOptions>(),()=>new RealtimeTrackingClient(sp.GetRequiredService<IAuthenticationSession>(),sp.GetRequiredService<AuthenticationRefreshCoordinator>(),configuration)));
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

            services.AddHttpClient<ITripApiClient, TripApiClient>(client =>
            {
                client.BaseAddress = baseAddress;
                client.Timeout = TimeSpan.FromSeconds(20);
            }).AddHttpMessageHandler<AuthenticatedHttpHandler>();

            services.AddHttpClient<IIncidentApiClient, IncidentApiClient>(client =>
            {
                client.BaseAddress = baseAddress;
                client.Timeout = TimeSpan.FromSeconds(20);
            }).AddHttpMessageHandler<AuthenticatedHttpHandler>();

            services.AddHttpClient<ICustomerApiClient, CustomerApiClient>(client =>
            {
                client.BaseAddress = baseAddress;
                client.Timeout = TimeSpan.FromSeconds(20);
            }).AddHttpMessageHandler<AuthenticatedHttpHandler>();
            services.AddHttpClient<IRegularCustomerApiClient, RegularCustomerApiClient>(client =>
            {
                client.BaseAddress = baseAddress;
                client.Timeout = TimeSpan.FromSeconds(30);
            }).AddHttpMessageHandler<AuthenticatedHttpHandler>().RemoveAllLoggers();
            services.AddTransient<RegularCustomerViewModel>();
            services.AddHttpClient<ITransportRequestApiClient,TransportRequestApiClient>(client =>
            {
                client.BaseAddress = baseAddress;
                client.Timeout = TimeSpan.FromSeconds(20);
            })
            .AddHttpMessageHandler<AuthenticatedHttpHandler>()
            .RemoveAllLoggers();
            services.AddSingleton<RequestReviewCoordinator>();
            services.AddHttpClient<Log37ApiClient>(client =>
            {
                client.BaseAddress = baseAddress;
                client.Timeout = TimeSpan.FromSeconds(30);
            }).AddHttpMessageHandler<AuthenticatedHttpHandler>().RemoveAllLoggers();
            services.AddHttpClient<IQuotationApiClient, QuotationApiClient>(client =>
            {
                client.BaseAddress = baseAddress;
                client.Timeout = TimeSpan.FromSeconds(20);
            }).AddHttpMessageHandler<AuthenticatedHttpHandler>().RemoveAllLoggers();
            services.AddHttpClient<StaffWorkspaceApiClient>(client => { client.BaseAddress = baseAddress; client.Timeout = TimeSpan.FromSeconds(25); }).AddHttpMessageHandler<AuthenticatedHttpHandler>();
            services.AddHttpClient<StaffAccountsApiClient>(client =>
            {
                client.BaseAddress = baseAddress;
                client.Timeout = TimeSpan.FromSeconds(20);
            }).AddHttpMessageHandler<AuthenticatedHttpHandler>().RemoveAllLoggers();
            services.AddHttpClient<IDirectAssignmentApiClient, TripApiClient>(client => { client.BaseAddress = baseAddress; client.Timeout = TimeSpan.FromSeconds(20); }).AddHttpMessageHandler<AuthenticatedHttpHandler>();
            services.AddTransient<QuotationListViewModel>();
            services.AddHttpClient<IContractApiClient, ContractApiClient>(client =>
            {
                client.BaseAddress = baseAddress;
                client.Timeout = TimeSpan.FromSeconds(60);
            }).AddHttpMessageHandler<AuthenticatedHttpHandler>().RemoveAllLoggers();
            services.AddHttpClient("final-payments", c => c.BaseAddress = baseAddress).AddHttpMessageHandler<AuthenticatedHttpHandler>().RemoveAllLoggers();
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

            _serviceProvider = services.BuildServiceProvider();
            Commands.AsyncRelayCommand.DefaultErrorHandler = HandleUnexpectedCommandError;
            var loginWindow = _serviceProvider.GetRequiredService<LoginWindow>();
            MainWindow = loginWindow;
            loginWindow.Show();
        }

        private void HandleUnexpectedCommandError(Exception ex)
        {
            if (Dispatcher.HasShutdownStarted)
            {
                return;
            }

            Dispatcher.BeginInvoke(() =>
            {
                if (Dispatcher.HasShutdownStarted)
                {
                    return;
                }

                MessageBox.Show(
                    "Không thể hoàn tất thao tác. Vui lòng thử lại hoặc làm mới dữ liệu.",
                    "Lỗi thao tác",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            });
        }

        protected override void OnExit(ExitEventArgs e)
        {
            _serviceProvider?.DisposeAsync().AsTask().GetAwaiter().GetResult();
            base.OnExit(e);
        }
    }

}
