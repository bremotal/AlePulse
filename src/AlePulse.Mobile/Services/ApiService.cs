using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Threading.Tasks;
using Microsoft.Maui.Storage;

namespace AlePulse.Mobile.Services;

public static class ApiService
{
    private static readonly HttpClient _client;
    public static string? LastError { get; private set; }

    static ApiService()
    {
        var baseUrl = "https://alepulse-api.onrender.com";
        // Timeout alto no cliente: o tempo de cada tentativa Ã© controlado
        // pelo SendAsyncWithRetry (30s por chamada comum, 90s para upload).
        _client = new HttpClient { BaseAddress = new Uri(baseUrl), Timeout = TimeSpan.FromSeconds(100) };
        _client.DefaultRequestHeaders.Add("ngrok-skip-browser-warning", "69420");
    }

    private static void SetLastError(string message)
    {
        LastError = message;
        CrashReportService.AddBreadcrumb($"API erro: {message[..Math.Min(150, message.Length)]}");
    }

    private static string NetworkError(Exception ex)
    {
        return ex is TaskCanceledException ? "Tempo esgotado (timeout)" : $"Falha de rede: {ex.Message}";
    }

    // Bug 2: re-tentativa automÃ¡tica de rede.
    // O servidor estÃ¡ no plano gratuito do Render e "adormece" depois de um
    // tempo sem uso; a primeira chamada pode demorar ou falhar enquanto ele
    // acorda. Este mÃ©todo tenta atÃ© 3 vezes (1 original + 2 extras), com uma
    // pausa entre as tentativas. Se todas falharem, preenche o LastError com
    // uma mensagem amigÃ¡vel e devolve null â€” cada mÃ©todo da API trata o null
    // devolvendo o mesmo valor padrÃ£o de antes.
    private static async Task<HttpResponseMessage?> SendAsyncWithRetry(Func<Task<HttpResponseMessage>> attempt, int timeoutSeconds = 30)
    {
        const int maxAttempts = 3;
        Exception? lastException = null;

        for (int attemptNumber = 1; attemptNumber <= maxAttempts; attemptNumber++)
        {
            var task = attempt();
            try
            {
                return await task.WaitAsync(TimeSpan.FromSeconds(timeoutSeconds));
            }
            catch (Exception ex) when (ex is HttpRequestException || ex is TimeoutException || ex is TaskCanceledException || ex is IOException || ex is System.Net.WebException)
            {
                // A tentativa abandonada continua rodando por baixo dos panos.
                // "Observamos" o resultado dela aqui para que um erro tardio nÃ£o
                // entre no log como um falso "ALEPULSE CRASH".
                _ = task.ContinueWith(t =>
                {
                    if (t.IsFaulted)
                    {
                        _ = t.Exception;
                    }
                    else if (t.Status == TaskStatus.RanToCompletion)
                    {
                        t.Result?.Dispose();
                    }
                }, TaskScheduler.Default);

                lastException = ex;
                CrashReportService.AddBreadcrumb($"API: tentativa {attemptNumber} de {maxAttempts} falhou ({NetworkError(ex)})");

                if (attemptNumber < maxAttempts)
                {
                    await Task.Delay(attemptNumber == 1 ? 2000 : 5000);
                }
            }
        }

        SetLastError(lastException is TimeoutException or TaskCanceledException
            ? "O servidor demorou para responder. Tente novamente em alguns segundos."
            : "Sem conexÃ£o com o servidor. Verifique sua internet e tente novamente.");
        return null;
    }

    public static string GetAbsoluteUrl(string relativeUrl)
    {
        if (string.IsNullOrEmpty(relativeUrl)) return string.Empty;
        if (relativeUrl.StartsWith("http")) return relativeUrl;
        return $"{_client.BaseAddress}{relativeUrl.TrimStart('/')}";
    }

    public static void SetToken(string token)
    {
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
    }

    public static async Task<bool> IsUserLoggedInAsync()
    {
        try
        {
            var token = await SecureStorage.GetAsync("auth_token");
            if (!string.IsNullOrEmpty(token))
            {
                SetToken(token);
                return true;
            }
            return false;
        }
        catch
        {
            return false;
        }
    }

    public static Task LogoutAsync()
    {
        try
    	{
        SecureStorage.Remove("auth_token");
        _client.DefaultRequestHeaders.Authorization = null;
    	}
    catch { }

    return Task.CompletedTask;
}

    public static async Task<string?> LoginAsync(string email, string password)
    {
        try
        {
            var response = await SendAsyncWithRetry(() => _client.PostAsJsonAsync("/api/Users/login", new { email, password }));
            if (response is null) return null;

            if (response.IsSuccessStatusCode)
            {
                var result = await response.Content.ReadFromJsonAsync<LoginResponse>();
                if (result?.Token != null)
                {
                    await SecureStorage.SetAsync("auth_token", result.Token);
                    SetToken(result.Token);
                }
                return result?.Token;
            }
            return null;
        }
        catch (Exception ex)
        {
            SetLastError(NetworkError(ex));
            return null;
        }
    }

    public static async Task<bool> RegisterAsync(string name, string email, string password)
    {
        try
        {
            var dto = new { name, email, password };
            var response = await SendAsyncWithRetry(() => _client.PostAsJsonAsync("/api/Users/register", dto));
            if (response is null) return false;

            return response.IsSuccessStatusCode;
        }
        catch (Exception ex)
        {
            SetLastError(NetworkError(ex));
            return false;
        }
    }

    public static async Task<List<Models.WorkoutProgramDto>> GetProgramsAsync()
    {
        try
        {
            var response = await SendAsyncWithRetry(() => _client.GetAsync("/api/WorkoutPrograms"));
            if (response is null) return new List<Models.WorkoutProgramDto>();

            if (response.IsSuccessStatusCode)
            {
                return await response.Content.ReadFromJsonAsync<List<Models.WorkoutProgramDto>>() ?? new List<Models.WorkoutProgramDto>();
            }
            return new List<Models.WorkoutProgramDto>();
        }
        catch (Exception ex)
        {
            SetLastError(NetworkError(ex));
            return new List<Models.WorkoutProgramDto>();
        }
    }

    public static async Task<Models.WorkoutProgramDto?> GetProgramByIdAsync(Guid id)
    {
        try
        {
            var response = await SendAsyncWithRetry(() => _client.GetAsync($"/api/WorkoutPrograms/{id}"));
            if (response is null) return null;

            if (response.IsSuccessStatusCode)
            {
                return await response.Content.ReadFromJsonAsync<Models.WorkoutProgramDto>();
            }
            return null;
        }
        catch (Exception ex)
        {
            SetLastError(NetworkError(ex));
            return null;
        }
    }

    public static async Task<bool> CreateProgramAsync(string name, string description)
    {
        try
        {
            var dto = new { name, description };
            var response = await SendAsyncWithRetry(() => _client.PostAsJsonAsync("/api/WorkoutPrograms", dto));
            if (response is null) return false;

            if (!response.IsSuccessStatusCode) SetLastError($"{response.StatusCode} - {await response.Content.ReadAsStringAsync()}");
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex)
        {
            SetLastError(NetworkError(ex));
            return false;
        }
    }

    public static async Task<bool> UpdateProgramAsync(Guid id, string name, string description)
    {
        try
        {
            var dto = new { name, description };
            var response = await SendAsyncWithRetry(() => _client.PutAsJsonAsync($"/api/WorkoutPrograms/{id}", dto));
            if (response is null) return false;

            if (!response.IsSuccessStatusCode) SetLastError($"{response.StatusCode} - {await response.Content.ReadAsStringAsync()}");
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex)
        {
            SetLastError(NetworkError(ex));
            return false;
        }
    }

    public static async Task<bool> DeleteProgramAsync(Guid id)
    {
        try
        {
            var response = await SendAsyncWithRetry(() => _client.DeleteAsync($"/api/WorkoutPrograms/{id}"));
            if (response is null) return false;

            if (!response.IsSuccessStatusCode) SetLastError($"{response.StatusCode} - {await response.Content.ReadAsStringAsync()}");
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex)
        {
            SetLastError(NetworkError(ex));
            return false;
        }
    }

    public static async Task<bool> AddWorkoutToProgramAsync(Guid programId, string name, string description)
    {
        try
        {
            var dto = new { name, description };
            var response = await SendAsyncWithRetry(() => _client.PostAsJsonAsync($"/api/WorkoutPrograms/{programId}/workouts", dto));
            if (response is null) return false;

            if (!response.IsSuccessStatusCode) SetLastError($"{response.StatusCode} - {await response.Content.ReadAsStringAsync()}");
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex)
        {
            SetLastError(NetworkError(ex));
            return false;
        }
    }

    public static async Task<Models.WorkoutDetailDto?> GetWorkoutByIdAsync(Guid id)
    {
        try
        {
            var response = await SendAsyncWithRetry(() => _client.GetAsync($"/api/Workouts/{id}"));
            if (response is null) return null;

            if (response.IsSuccessStatusCode)
            {
                return await response.Content.ReadFromJsonAsync<Models.WorkoutDetailDto>();
            }
            return null;
        }
        catch (Exception ex)
        {
            SetLastError(NetworkError(ex));
            return null;
        }
    }

    public static async Task<bool> UpdateWorkoutAsync(Guid id, string name, string description)
    {
        try
        {
            var dto = new { name, description };
            var response = await SendAsyncWithRetry(() => _client.PutAsJsonAsync($"/api/Workouts/{id}", dto));
            if (response is null) return false;

            if (!response.IsSuccessStatusCode) SetLastError($"{response.StatusCode} - {await response.Content.ReadAsStringAsync()}");
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex)
        {
            SetLastError(NetworkError(ex));
            return false;
        }
    }

    public static async Task<bool> DeleteWorkoutAsync(Guid id)
    {
        try
        {
            var response = await SendAsyncWithRetry(() => _client.DeleteAsync($"/api/Workouts/{id}"));
            if (response is null) return false;

            if (!response.IsSuccessStatusCode) SetLastError($"{response.StatusCode} - {await response.Content.ReadAsStringAsync()}");
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex)
        {
            SetLastError(NetworkError(ex));
            return false;
        }
    }

    // v3: restaurados conforme o GitHub (commit de 19/11) â€” a lista de treinos
    // da Home vem dos PROGRAMAS (cada WorkoutProgramDto traz .Workouts; nÃ£o
    // existe rota GET /api/Workouts) e "criar treino" na Home cria um programa.
    public static async Task<List<Models.WorkoutDto>> GetWorkoutsAsync()
    {
        var programs = await GetProgramsAsync();
        return programs
            .SelectMany(program => program.Workouts ?? Enumerable.Empty<Models.WorkoutDto>())
            .ToList();
    }

    public static Task<bool> CreateWorkoutAsync(string name, string? description)
    {
        return CreateProgramAsync(name, description ?? string.Empty);
    }

    public static async Task<bool> AddExerciseToWorkoutAsync(Guid workoutId, Guid exerciseId, int sets, int reps, decimal weight, int rest)
    {
        try
        {
            var dto = new { exerciseId, sets, repetitions = reps, weight, restSeconds = rest };
            var response = await SendAsyncWithRetry(() => _client.PostAsJsonAsync($"/api/Workouts/{workoutId}/exercises", dto));
            if (response is null) return false;

            if (!response.IsSuccessStatusCode) SetLastError($"{response.StatusCode} - {await response.Content.ReadAsStringAsync()}");
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex)
        {
            SetLastError(NetworkError(ex));
            return false;
        }
    }

    public static async Task<bool> DeleteWorkoutExerciseAsync(Guid workoutId, Guid workoutExerciseId)
    {
        try
        {
            var response = await SendAsyncWithRetry(() => _client.DeleteAsync($"/api/Workouts/{workoutId}/exercises/{workoutExerciseId}"));
            if (response is null) return false;

            if (!response.IsSuccessStatusCode) SetLastError($"{response.StatusCode} - {await response.Content.ReadAsStringAsync()}");
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex)
        {
            SetLastError(NetworkError(ex));
            return false;
        }
    }

    public static async Task<bool> UpdateWorkoutExerciseAsync(Guid workoutId, Guid exerciseId, int sets, int reps, decimal weight, int rest)
    {
        try
        {
            var dto = new { sets, repetitions = reps, weight, restSeconds = rest };
            var response = await SendAsyncWithRetry(() => _client.PutAsJsonAsync($"/api/Workouts/{workoutId}/exercises/{exerciseId}", dto));
            if (response is null) return false;

            if (!response.IsSuccessStatusCode) SetLastError($"{response.StatusCode} - {await response.Content.ReadAsStringAsync()}");
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex)
        {
            SetLastError(NetworkError(ex));
            return false;
        }
    }

    public static async Task<bool> ReorderExercisesAsync(Guid workoutId, List<Guid> exerciseIds)
    {
        try
        {
            var dto = new { exerciseIds };
            var response = await SendAsyncWithRetry(() => _client.PutAsJsonAsync($"/api/Workouts/{workoutId}/exercises/reorder", dto));
            if (response is null) return false;

            if (!response.IsSuccessStatusCode)
            {
                SetLastError($"{response.StatusCode} - {await response.Content.ReadAsStringAsync()}");
            }
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex)
        {
            SetLastError(NetworkError(ex));
            return false;
        }
    }

    public static async Task<List<Models.ExerciseDto>> GetExercisesAsync()
    {
        try
        {
            var response = await SendAsyncWithRetry(() => _client.GetAsync("/api/Exercises"));
            if (response is null) return new List<Models.ExerciseDto>();

            if (response.IsSuccessStatusCode)
            {
                return await response.Content.ReadFromJsonAsync<List<Models.ExerciseDto>>() ?? new List<Models.ExerciseDto>();
            }
            return new List<Models.ExerciseDto>();
        }
        catch (Exception ex)
        {
            SetLastError(NetworkError(ex));
            return new List<Models.ExerciseDto>();
        }
    }

    public static async Task<Models.ExerciseDto?> CreateExerciseAsync(string name)
    {
        try
        {
            var dto = new { name, primaryMuscleGroup = "Personalizado", secondaryMuscleGroup = "", equipment = "", difficulty = "IntermediÃ¡rio", instructions = "" };
            var response = await SendAsyncWithRetry(() => _client.PostAsJsonAsync("/api/Exercises", dto));
            if (response is null) return null;

            if (response.IsSuccessStatusCode)
            {
                return await response.Content.ReadFromJsonAsync<Models.ExerciseDto>();
            }
            return null;
        }
        catch (Exception ex)
        {
            SetLastError(NetworkError(ex));
            return null;
        }
    }

    public static async Task<bool> DeleteExerciseAsync(Guid exerciseId)
    {
        try
        {
            var response = await SendAsyncWithRetry(() => _client.DeleteAsync($"/api/Exercises/{exerciseId}"));
            if (response is null) return false;

            if (!response.IsSuccessStatusCode)
            {
                SetLastError($"{response.StatusCode} - {await response.Content.ReadAsStringAsync()}");
            }
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex)
        {
            SetLastError(NetworkError(ex));
            return false;
        }
    }

    public static async Task<bool> UploadExerciseImageAsync(Guid exerciseId, FileResult file)
    {
        try
        {
            // O conteÃºdo Ã© recriado dentro da funÃ§Ã£o porque o stream de upload
            // sÃ³ pode ser lido uma vez â€” em cada nova tentativa o arquivo Ã©
            // reaberto do zero.
            var response = await SendAsyncWithRetry(async () =>
            {
                using var content = new MultipartFormDataContent();
                var stream = await file.OpenReadAsync();
                content.Add(new StreamContent(stream), "file", file.FileName);
                return await _client.PostAsync($"/api/Exercises/{exerciseId}/media/upload", content);
            }, timeoutSeconds: 90);
            if (response is null) return false;

            if (!response.IsSuccessStatusCode) SetLastError($"{response.StatusCode} - {await response.Content.ReadAsStringAsync()}");
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex)
        {
            SetLastError(NetworkError(ex));
            return false;
        }
    }

    public static async Task<List<Models.ExerciseSetDto>> GetHistoryAsync(Guid exerciseId)
    {
        try
        {
            var response = await SendAsyncWithRetry(() => _client.GetAsync($"/api/History/{exerciseId}"));
            if (response is null) return new List<Models.ExerciseSetDto>();

            if (response.IsSuccessStatusCode)
            {
                return await response.Content.ReadFromJsonAsync<List<Models.ExerciseSetDto>>() ?? new List<Models.ExerciseSetDto>();
            }
            return new List<Models.ExerciseSetDto>();
        }
        catch (Exception ex)
        {
            SetLastError(NetworkError(ex));
            return new List<Models.ExerciseSetDto>();
        }
    }

    public static async Task<List<Guid>> GetCompletedExercisesTodayAsync(Guid workoutId)
    {
        try
        {
            var response = await SendAsyncWithRetry(() => _client.GetAsync($"/api/History/completed-today/{workoutId}"));
            if (response is null) return new List<Guid>();

            if (response.IsSuccessStatusCode)
            {
                return await response.Content.ReadFromJsonAsync<List<Guid>>() ?? new List<Guid>();
            }
            return new List<Guid>();
        }
        catch (Exception ex)
        {
            SetLastError(NetworkError(ex));
            return new List<Guid>();
        }
    }

    public static async Task<bool> LogSetAsync(Guid workoutId, Guid exerciseId, int setNumber, decimal weight, int reps)
    {
        try
        {
            var dto = new { setNumber, weight, repetitions = reps };
            var response = await SendAsyncWithRetry(() => _client.PostAsJsonAsync($"/api/History/{workoutId}/{exerciseId}", dto));
            if (response is null) return false;

            if (!response.IsSuccessStatusCode) SetLastError($"{response.StatusCode} - {await response.Content.ReadAsStringAsync()}");
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex)
        {
            SetLastError(NetworkError(ex));
            return false;
        }
    }

    public static async Task<bool> UpdateSetAsync(Guid setId, int setNumber, decimal weight, int reps)
    {
        try
        {
            var dto = new { setNumber, weight, repetitions = reps };
            var response = await SendAsyncWithRetry(() => _client.PutAsJsonAsync($"/api/History/{setId}", dto));
            if (response is null) return false;

            if (!response.IsSuccessStatusCode) SetLastError($"{response.StatusCode} - {await response.Content.ReadAsStringAsync()}");
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex)
        {
            SetLastError(NetworkError(ex));
            return false;
        }
    }

    public static async Task<bool> DeleteSetAsync(Guid setId)
    {
        try
        {
            var response = await SendAsyncWithRetry(() => _client.DeleteAsync($"/api/History/{setId}"));
            if (response is null) return false;

            if (!response.IsSuccessStatusCode) SetLastError($"{response.StatusCode} - {await response.Content.ReadAsStringAsync()}");
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex)
        {
            SetLastError(NetworkError(ex));
            return false;
        }
    }

    public static async Task<Models.ProfileDto?> GetMyProfileAsync()
    {
        try
        {
            var response = await SendAsyncWithRetry(() => _client.GetAsync("/api/Users/me"));
            if (response is null) return null;

            if (response.IsSuccessStatusCode)
            {
                return await response.Content.ReadFromJsonAsync<Models.ProfileDto>();
            }
            return null;
        }
        catch (Exception ex)
        {
            SetLastError(NetworkError(ex));
            return null;
        }
    }

    public static async Task<bool> UpdateProfileAsync(string name, string email, decimal? weight, decimal? height, string? goal)
    {
        try
        {
            var dto = new { name, email, weight, height, trainingGoal = goal };
            var response = await SendAsyncWithRetry(() => _client.PutAsJsonAsync("/api/Users/update-profile", dto));
            if (response is null) return false;

            if (!response.IsSuccessStatusCode)
            {
                SetLastError($"{response.StatusCode} - {await response.Content.ReadAsStringAsync()}");
            }
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex)
        {
            SetLastError(NetworkError(ex));
            return false;
        }
    }

    public static async Task<bool> ChangePasswordAsync(string currentPassword, string newPassword)
    {
        try
        {
            var dto = new { currentPassword, newPassword };
            var response = await SendAsyncWithRetry(() => _client.PutAsJsonAsync("/api/Users/change-password", dto));
            if (response is null) return false;

            if (!response.IsSuccessStatusCode)
            {
                SetLastError($"{response.StatusCode} - {await response.Content.ReadAsStringAsync()}");
            }
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex)
        {
            SetLastError(NetworkError(ex));
            return false;
        }
    }
}

public class LoginResponse
{
    public string? Token { get; set; }
<<<<<<< HEAD
}
=======
}

>>>>>>> 7cba722 (fixup! v1.6.0 build 3: correcao de crash ao retornar ao app)
