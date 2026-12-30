using AlePulse.Mobile.Services;

namespace AlePulse.Mobile.Views;

public partial class LoginPage : ContentPage
{
    public LoginPage()
    {
        InitializeComponent();
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();

        bool isLogged = await ApiService.IsUserLoggedInAsync();
        if (isLogged)
        {
            StartMigrationInBackground();
            Application.Current!.Windows[0].Page = new ProgramsPage();
        }
    }

    private async void OnLoginClicked(object? sender, EventArgs e)
    {
        ErrorLabel.IsVisible = false;
        LoginButton.IsVisible = false;
        LoadingSpinner.IsVisible = true;
        LoadingSpinner.IsRunning = true;

        try
        {
            var token = await ApiService.LoginAsync(EmailEntry.Text, PasswordEntry.Text);

            if (!string.IsNullOrEmpty(token))
            {
                ApiService.SetToken(token);
                StartMigrationInBackground();

                Application.Current!.Windows[0].Page = new ProgramsPage();
            }
            else
            {
                ErrorLabel.Text = "E-mail ou senha inválidos.";
                ErrorLabel.IsVisible = true;
            }
        }
        catch
        {
            ErrorLabel.Text = "Erro de conexão com o servidor. Verifique o IP e o Firewall.";
            ErrorLabel.IsVisible = true;
        }
        finally
        {
            LoadingSpinner.IsRunning = false;
            LoadingSpinner.IsVisible = false;
            LoginButton.IsVisible = true;
        }
    }

    private void OnRegisterClicked(object? sender, EventArgs e)
    {
        Application.Current!.Windows[0].Page = new RegisterPage();
    }

    private static void StartMigrationInBackground()
    {
        _ = Task.Run(async () =>
        {
            try
            {
                var result = await DataMigrator.RunIfNeededAsync();
                CrashReportService.AddBreadcrumb(result.Success
                    ? $"Migração concluída: {result.Message}"
                    : $"Migração pendente: {result.Message}");
            }
            catch (Exception ex)
            {
                CrashReportService.AddBreadcrumb($"Migração falhou: {ex.Message}");
            }
        });
    }
}

