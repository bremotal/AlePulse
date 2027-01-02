using AlePulse.Mobile.Services;
using System.IO;
using System.Threading;

namespace AlePulse.Mobile.Views;

public partial class ProfilePage : ContentPage
{
    public ProfilePage()
    {
        InitializeComponent();
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        CrashReportService.AddBreadcrumb("ProfilePage aberta");
        await LoadProfile();
    }

    private async Task LoadProfile()
    {
        try
        {
            var profile = await LocalDatabase.GetMyProfileAsync();
            if (profile != null)
            {
                NameLabel.Text = profile.Name;
                EmailLabel.Text = profile.Email;

                WeightLabel.Text = profile.Weight.HasValue ? profile.Weight.Value.ToString("F1") : "---";
                HeightLabel.Text = profile.Height.HasValue ? profile.Height.Value.ToString("F0") : "---";
                GoalLabel.Text = !string.IsNullOrEmpty(profile.TrainingGoal) ? profile.TrainingGoal : "---";
            }
            else
            {
                await DisplayAlertAsync("Sem conexão", "Não foi possível carregar o perfil. Verifique sua internet e volte a esta tela.", "OK");
            }
        }
        catch (Exception ex)
        {
            CrashReportService.AddBreadcrumb($"Erro ao carregar perfil: {ex.Message}");
        }
    }

    private async void OnEditProfileClicked(object sender, EventArgs e)
    {
        string newName = await DisplayPromptAsync("Editar Nome", "Digite seu nome:", "OK", "Cancelar", initialValue: NameLabel.Text);
        if (string.IsNullOrWhiteSpace(newName)) return;

        string newEmail = await DisplayPromptAsync("Editar E-mail", "Digite seu e-mail:", "OK", "Cancelar", initialValue: EmailLabel.Text, keyboard: Keyboard.Email);
        if (string.IsNullOrWhiteSpace(newEmail)) return;

        string weightStr = await DisplayPromptAsync("Peso (kg)", "Digite seu peso atual:", "OK", "Cancelar", initialValue: WeightLabel.Text == "---" ? "" : WeightLabel.Text, keyboard: Keyboard.Numeric);
        decimal? newWeight = decimal.TryParse(weightStr, out var w) ? w : null;

        string heightStr = await DisplayPromptAsync("Altura (cm)", "Digite sua altura:", "OK", "Cancelar", initialValue: HeightLabel.Text == "---" ? "" : HeightLabel.Text, keyboard: Keyboard.Numeric);
        decimal? newHeight = decimal.TryParse(heightStr, out var h) ? h : null;

        string newGoal = await DisplayPromptAsync("Objetivo", "Qual seu objetivo? (ex: Hipertrofia)", "OK", "Cancelar", initialValue: GoalLabel.Text == "---" ? "" : GoalLabel.Text);

        bool success = await LocalDatabase.UpdateProfileAsync(newName, newEmail, newWeight, newHeight, newGoal);
        if (success)
        {
            await DisplayAlertAsync("Sucesso", "Dados atualizados!", "OK");
            await LoadProfile();
        }
        else
        {
            await DisplayAlertAsync("Erro", $"Não foi possível atualizar.\n{LocalDatabase.LastError}", "OK");
        }
    }

    private async void OnChangePasswordClicked(object sender, EventArgs e)
    {
        string currentPass = await DisplayPromptAsync("Senha Atual", "Digite sua senha atual:", "OK", "Cancelar");
        if (string.IsNullOrWhiteSpace(currentPass)) return;

        string newPass = await DisplayPromptAsync("Nova Senha", "Digite sua nova senha:", "OK", "Cancelar");
        if (string.IsNullOrWhiteSpace(newPass)) return;

        bool success = await LocalDatabase.ChangePasswordAsync(currentPass, newPass);
        if (success)
        {
            await DisplayAlertAsync("Sucesso", "Senha alterada com sucesso!", "OK");
        }
        else
        {
            await DisplayAlertAsync("Erro", $"Não foi possível alterar a senha.\n{LocalDatabase.LastError}", "OK");
        }
    }

    private async void OnExportBackupClicked(object sender, EventArgs e)
    {
        try
        {
            var arquivoTemp = await LocalDatabase.ExportDatabaseAsync();
            if (arquivoTemp is null)
            {
                await DisplayAlertAsync("Erro", LocalDatabase.LastError ?? "Nao foi possivel gerar o backup.", "OK");
                return;
            }
            var nome = "alepulse-backup-" + DateTime.Now.ToString("yyyy-MM-dd-HHmm") + ".zip";
            string? destino = null;
            string? falha = null;
            try
            {
                using var fluxo = File.OpenRead(arquivoTemp);
                var resultado = await CommunityToolkit.Maui.Storage.FileSaver.Default.SaveAsync(nome, fluxo, CancellationToken.None);
                if (resultado.IsSuccessful)
                {
                    destino = resultado.FilePath;
                }
                else if (!resultado.IsCancelled)
                {
                    falha = resultado.Exception?.Message ?? "Falha ao salvar o backup.";
                }
            }
            finally
            {
                File.Delete(arquivoTemp);
            }
            if (destino is not null)
            {
                await DisplayAlertAsync("Sucesso", "Backup salvo em: " + destino, "OK");
            }
            else if (falha is not null)
            {
                await DisplayAlertAsync("Erro", falha, "OK");
            }
            else
            {
                await DisplayAlertAsync("Aviso", "Backup cancelado.", "OK");
            }
        }
        catch (Exception ex)
        {
            await DisplayAlertAsync("Erro", ex.Message, "OK");
        }
    }

    private async void OnImportBackupClicked(object sender, EventArgs e)
    {
        var confirmado = await DisplayAlertAsync("Restaurar backup", "O backup escolhido VAI SUBSTITUIR todos os dados atuais do app (rollback). No fim da restauracao o app sera fechado. Continuar?", "Restaurar", "Cancelar");
        if (!confirmado) return;
        try
        {
            var arquivo = await Microsoft.Maui.Storage.FilePicker.PickAsync(new Microsoft.Maui.Storage.PickOptions
            {
                PickerTitle = "Escolha o arquivo de backup (.zip ou .db)"
            });
            if (arquivo is null) return;
            var entrada = Path.Combine(FileSystem.CacheDirectory, "backup-entrada.db");
            await using (var fluxo = await arquivo.OpenReadAsync())
            await using (var saida = File.Create(entrada))
            {
                await fluxo.CopyToAsync(saida);
            }
            var ok = await LocalDatabase.ImportDatabaseAsync(entrada);
            File.Delete(entrada);
            if (ok)
            {
                await DisplayAlertAsync("Sucesso", "Backup restaurado com sucesso! O app vai fechar agora. Abra o AlePulse novamente para conferir os dados restaurados.", "OK");
                Application.Current!.Quit();
            }
            else
            {
                await DisplayAlertAsync("Erro", LocalDatabase.LastError ?? "Nao foi possivel restaurar o backup.", "OK");
            }
        }
        catch (Exception ex)
        {
            await DisplayAlertAsync("Erro", ex.Message, "OK");
        }
    }

    private async void OnLogoutClicked(object sender, EventArgs e)
    {
        await LocalDatabase.LogoutAsync();
        Application.Current!.MainPage = new LoginPage();
    }

    private void OnBackClicked(object sender, EventArgs e)
    {
        Application.Current!.MainPage = new ProgramsPage();
    }

    private void OnReportClicked(object sender, EventArgs e)
    {
        Application.Current!.MainPage = new ReportProblemPage(fromProfile: true);
    }
}