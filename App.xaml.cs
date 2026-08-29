using System.Windows;
using System.Windows.Threading;
using LocalCodingIntelligence.Services;
using LocalCodingIntelligence.ViewModels;
using LocalCodingIntelligence.Views;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace LocalCodingIntelligence;

public partial class App : Application
{
    private IServiceProvider _services = null!;
    private MainViewModel? _mainViewModel;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        var sc = new ServiceCollection();
        ConfigureServices(sc);
        _services = sc.BuildServiceProvider();

        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;

        // Load settings first.
        var settings = _services.GetRequiredService<ISettingsService>();
        settings.Load();

        _mainViewModel = _services.GetRequiredService<MainViewModel>();
        var window = new MainWindow { DataContext = _mainViewModel };
        MainWindow = window;
        window.Show();

        _ = _mainViewModel.InitializeAsync();
    }

    private static void ConfigureServices(IServiceCollection sc)
    {
        sc.AddLogging(b =>
        {
            b.SetMinimumLevel(LogLevel.Information);
            b.AddDebug();
            b.AddProvider(new FileLoggerProvider());
        });

        sc.AddSingleton<ISettingsService, SettingsService>();
        sc.AddSingleton<IProjectRegistryService, ProjectRegistryService>();
        sc.AddSingleton<IRepositoryService, RepositoryService>();
        sc.AddSingleton<ITrigramIndexService, TrigramIndexService>();
        sc.AddSingleton<ISemanticIndexService, SemanticIndexService>();
        sc.AddSingleton<ICodeGraphService, CodeGraphService>();
        sc.AddSingleton<ICodeRetrievalService, CodeRetrievalService>();
        sc.AddSingleton<IWorkspaceEditService, WorkspaceEditService>();
        sc.AddSingleton<IBuildService, BuildService>();
        sc.AddSingleton<IFileWatcherService, FileWatcherService>();
        sc.AddSingleton<IChatStore, ChatStore>();
        sc.AddSingleton<IPromptTraceLogger, PromptTraceLogger>();
        sc.AddSingleton<IFoundryLocalService, FoundryLocalService>();
        sc.AddSingleton<IChatOrchestrator, ChatOrchestrator>();

        sc.AddSingleton<ExplorerViewModel>();
        sc.AddSingleton<ChatViewModel>();
        sc.AddSingleton<MainViewModel>();
    }

    protected override async void OnExit(ExitEventArgs e)
    {
        try
        {
            if (_mainViewModel is not null)
                await _mainViewModel.ShutdownAsync();
        }
        catch { /* best effort */ }
        base.OnExit(e);
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        var logger = _services.GetService<ILogger<App>>();
        logger?.LogError(e.Exception, "Unhandled dispatcher exception.");
        MessageBox.Show($"An unexpected error occurred:\n{e.Exception.Message}",
            "Local Coding Intelligence", MessageBoxButton.OK, MessageBoxImage.Error);
        e.Handled = true;
    }

    private void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        var logger = _services.GetService<ILogger<App>>();
        logger?.LogError(e.ExceptionObject as Exception, "Unhandled domain exception.");
    }
}
