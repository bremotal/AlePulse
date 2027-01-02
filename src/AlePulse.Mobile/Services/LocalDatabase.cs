using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using AlePulse.Domain.Entities;
using AlePulse.Domain.Enums;
using AlePulse.Infrastructure.Persistence;
using AlePulse.Mobile.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Maui.Storage;

namespace AlePulse.Mobile.Services;

public static class LocalDatabase
{
    public const string LocalUserEmail = "local@alepulse.app";

    public static string? LastError { get; private set; }

    private static readonly SemaphoreSlim _gate = new(1, 1);
    private static bool _initialized;

    private static string DbPath => Path.Combine(FileSystem.AppDataDirectory, "alepulse.db");

    public static DbContextOptions<AlePulseDbContext> CreateOptions()
    {
        return new DbContextOptionsBuilder<AlePulseDbContext>()
            .UseSqlite($"Data Source={DbPath}")
            .Options;
    }

    public static async Task InitializeAsync()
    {
        await EnsureInitializedAsync();
    }

    private static async Task EnsureInitializedAsync()
    {
        if (_initialized) return;

        await _gate.WaitAsync();
        try
        {
            if (_initialized) return;

            await using var db = new AlePulseDbContext(CreateOptions());
            await db.Database.EnsureCreatedAsync();
            await db.Database.ExecuteSqlAsync($"PRAGMA journal_mode=WAL");

            if (!await db.Users.AnyAsync())
            {
                db.Users.Add(new User
                {
                    Name = "Atleta",
                    Email = LocalUserEmail,
                    PasswordHash = string.Empty,
                    CreatedAt = DateTime.Now,
                    UpdatedAt = DateTime.Now
                });
                await db.SaveChangesAsync();
            }

            _initialized = true;
        }
        finally
        {
            _gate.Release();
        }
    }

    private static async Task<Guid> GetLocalUserIdAsync(AlePulseDbContext db)
    {
        return await db.Users
            .OrderBy(u => u.CreatedAt)
            .Select(u => u.Id)
            .FirstAsync();
    }

    private static void SetError(Exception ex)
    {
        LastError = ex.Message;
        CrashReportService.AddBreadcrumb($"DB erro: {ex.Message[..Math.Min(150, ex.Message.Length)]}");
    }

    public static async Task<List<WorkoutProgramDto>> GetProgramsAsync()
    {
        await EnsureInitializedAsync();
        await _gate.WaitAsync();
        try
        {
            await using var db = new AlePulseDbContext(CreateOptions());
            var userId = await GetLocalUserIdAsync(db);

            return await db.WorkoutPrograms
                .Where(p => p.UserId == userId && p.IsActive)
                .OrderBy(p => p.CreatedAt)
                .Select(p => new WorkoutProgramDto
                {
                    Id = p.Id,
                    Name = p.Name,
                    Description = p.Description,
                    Workouts = p.Workouts
                        .Where(w => w.IsActive)
                        .OrderBy(w => w.CreatedAt)
                        .Select(w => new WorkoutDto
                        {
                            Id = w.Id,
                            Name = w.Name,
                            Description = w.Description
                        })
                        .ToList()
                })
                .ToListAsync();
        }
        catch (Exception ex)
        {
            SetError(ex);
            return new List<WorkoutProgramDto>();
        }
        finally
        {
            _gate.Release();
        }
    }

    public static async Task<WorkoutProgramDto?> GetProgramByIdAsync(Guid programId)
    {
        await EnsureInitializedAsync();
        await _gate.WaitAsync();
        try
        {
            await using var db = new AlePulseDbContext(CreateOptions());
            var userId = await GetLocalUserIdAsync(db);

            return await db.WorkoutPrograms
                .Where(p => p.Id == programId && p.UserId == userId && p.IsActive)
                .Select(p => new WorkoutProgramDto
                {
                    Id = p.Id,
                    Name = p.Name,
                    Description = p.Description,
                    Workouts = p.Workouts
                        .Where(w => w.IsActive)
                        .OrderBy(w => w.CreatedAt)
                        .Select(w => new WorkoutDto
                        {
                            Id = w.Id,
                            Name = w.Name,
                            Description = w.Description
                        })
                        .ToList()
                })
                .FirstOrDefaultAsync();
        }
        catch (Exception ex)
        {
            SetError(ex);
            return null;
        }
        finally
        {
            _gate.Release();
        }
    }

    public static async Task<List<WorkoutDto>> GetWorkoutsAsync()
    {
        await EnsureInitializedAsync();
        await _gate.WaitAsync();
        try
        {
            await using var db = new AlePulseDbContext(CreateOptions());
            var userId = await GetLocalUserIdAsync(db);

            return await db.Workouts
                .Where(w => w.UserId == userId && w.IsActive)
                .OrderByDescending(w => w.CreatedAt)
                .Select(w => new WorkoutDto
                {
                    Id = w.Id,
                    Name = w.Name,
                    Description = w.Description
                })
                .ToListAsync();
        }
        catch (Exception ex)
        {
            SetError(ex);
            return new List<WorkoutDto>();
        }
        finally
        {
            _gate.Release();
        }
    }

    public static async Task<WorkoutDetailDto?> GetWorkoutByIdAsync(Guid workoutId)
    {
        await EnsureInitializedAsync();
        await _gate.WaitAsync();
        try
        {
            await using var db = new AlePulseDbContext(CreateOptions());
            var userId = await GetLocalUserIdAsync(db);

            var workout = await db.Workouts
                .Include(w => w.Exercises)
                    .ThenInclude(we => we.Exercise)
                        .ThenInclude(e => e.Medias)
                .FirstOrDefaultAsync(w => w.Id == workoutId && w.UserId == userId && w.IsActive);

            if (workout == null) return null;

            var sets = await db.ExerciseSets
                .Where(s => s.WorkoutSession.UserId == userId && s.WorkoutSession.WorkoutId == workoutId)
                .ToListAsync();

            var today = DateTime.Today;
            var completedToday = sets
                .Where(s => s.CompletedAt.HasValue && s.CompletedAt.Value.Date == today)
                .Select(s => s.ExerciseId)
                .Distinct()
                .ToList();

            return new WorkoutDetailDto
            {
                Id = workout.Id,
                Name = workout.Name,
                Description = workout.Description,
                Exercises = workout.Exercises
                    .Where(we => we.IsActive)
                    .OrderBy(we => we.Order)
                    .Select(we => new WorkoutExerciseDto
                    {
                        Id = we.Id,
                        ExerciseId = we.ExerciseId,
                        Exercise = MapExercise(we.Exercise),
                        Sets = we.Sets,
                        Repetitions = we.Repetitions,
                        Weight = we.Weight,
                        RestSeconds = we.RestSeconds,
                        IsCompletedToday = completedToday.Contains(we.ExerciseId),
                        Order = we.Order
                    })
                    .ToList()
            };
        }
        catch (Exception ex)
        {
            SetError(ex);
            return null;
        }
        finally
        {
            _gate.Release();
        }
    }

    public static async Task<bool> CreateProgramAsync(string name, string description)
    {
        await EnsureInitializedAsync();
        await _gate.WaitAsync();
        try
        {
            await using var db = new AlePulseDbContext(CreateOptions());
            var userId = await GetLocalUserIdAsync(db);

            db.WorkoutPrograms.Add(new WorkoutProgram
            {
                UserId = userId,
                Name = name,
                Description = description,
                CreatedAt = DateTime.Now,
                UpdatedAt = DateTime.Now
            });
            await db.SaveChangesAsync();
            return true;
        }
        catch (Exception ex)
        {
            SetError(ex);
            return false;
        }
        finally
        {
            _gate.Release();
        }
    }

    public static async Task<bool> UpdateProgramAsync(Guid programId, string name, string description)
    {
        await EnsureInitializedAsync();
        await _gate.WaitAsync();
        try
        {
            await using var db = new AlePulseDbContext(CreateOptions());
            var userId = await GetLocalUserIdAsync(db);

            var program = await db.WorkoutPrograms
                .FirstOrDefaultAsync(p => p.Id == programId && p.UserId == userId);
            if (program == null) return false;

            program.Name = name;
            program.Description = description;
            program.UpdatedAt = DateTime.Now;
            await db.SaveChangesAsync();
            return true;
        }
        catch (Exception ex)
        {
            SetError(ex);
            return false;
        }
        finally
        {
            _gate.Release();
        }
    }

    public static async Task<bool> DeleteProgramAsync(Guid programId)
    {
        await EnsureInitializedAsync();
        await _gate.WaitAsync();
        try
        {
            await using var db = new AlePulseDbContext(CreateOptions());
            var userId = await GetLocalUserIdAsync(db);

            var program = await db.WorkoutPrograms
                .FirstOrDefaultAsync(p => p.Id == programId && p.UserId == userId);
            if (program == null) return false;

            program.IsActive = false;
            program.UpdatedAt = DateTime.Now;
            await db.SaveChangesAsync();
            return true;
        }
        catch (Exception ex)
        {
            SetError(ex);
            return false;
        }
        finally
        {
            _gate.Release();
        }
    }

    public static async Task<bool> AddWorkoutToProgramAsync(Guid programId, string name, string description)
    {
        await EnsureInitializedAsync();
        await _gate.WaitAsync();
        try
        {
            await using var db = new AlePulseDbContext(CreateOptions());
            var userId = await GetLocalUserIdAsync(db);

            var program = await db.WorkoutPrograms
                .FirstOrDefaultAsync(p => p.Id == programId && p.UserId == userId);
            if (program == null) return false;

            db.Workouts.Add(new Workout
            {
                UserId = userId,
                WorkoutProgramId = programId,
                Name = name,
                Description = description,
                CreatedAt = DateTime.Now,
                UpdatedAt = DateTime.Now
            });
            await db.SaveChangesAsync();
            return true;
        }
        catch (Exception ex)
        {
            SetError(ex);
            return false;
        }
        finally
        {
            _gate.Release();
        }
    }

    public static async Task<bool> UpdateWorkoutAsync(Guid workoutId, string name, string description)
    {
        await EnsureInitializedAsync();
        await _gate.WaitAsync();
        try
        {
            await using var db = new AlePulseDbContext(CreateOptions());
            var userId = await GetLocalUserIdAsync(db);

            var workout = await db.Workouts
                .FirstOrDefaultAsync(w => w.Id == workoutId && w.UserId == userId);
            if (workout == null) return false;

            workout.Name = name;
            workout.Description = description;
            workout.UpdatedAt = DateTime.Now;
            await db.SaveChangesAsync();
            return true;
        }
        catch (Exception ex)
        {
            SetError(ex);
            return false;
        }
        finally
        {
            _gate.Release();
        }
    }

    public static async Task<bool> DeleteWorkoutAsync(Guid workoutId)
    {
        await EnsureInitializedAsync();
        await _gate.WaitAsync();
        try
        {
            await using var db = new AlePulseDbContext(CreateOptions());
            var userId = await GetLocalUserIdAsync(db);

            var workout = await db.Workouts
                .FirstOrDefaultAsync(w => w.Id == workoutId && w.UserId == userId);
            if (workout == null) return false;

            workout.IsActive = false;
            workout.UpdatedAt = DateTime.Now;
            await db.SaveChangesAsync();
            return true;
        }
        catch (Exception ex)
        {
            SetError(ex);
            return false;
        }
        finally
        {
            _gate.Release();
        }
    }

    public static async Task<bool> AddExerciseToWorkoutAsync(Guid workoutId, Guid exerciseId, int sets, int repetitions, decimal weight, int restSeconds)
    {
        await EnsureInitializedAsync();
        await _gate.WaitAsync();
        try
        {
            await using var db = new AlePulseDbContext(CreateOptions());
            var userId = await GetLocalUserIdAsync(db);

            var workout = await db.Workouts
                .FirstOrDefaultAsync(w => w.Id == workoutId && w.UserId == userId);
            if (workout == null) return false;

            if (!await db.Exercises.AnyAsync(e => e.Id == exerciseId)) return false;

            var maxOrder = await db.WorkoutExercises
                .Where(we => we.WorkoutId == workoutId)
                .MaxAsync(we => (int?)we.Order) ?? -1;

            db.WorkoutExercises.Add(new WorkoutExercise
            {
                WorkoutId = workoutId,
                ExerciseId = exerciseId,
                Order = maxOrder + 1,
                Sets = sets,
                Repetitions = repetitions,
                Weight = weight,
                RestSeconds = restSeconds,
                CreatedAt = DateTime.Now,
                UpdatedAt = DateTime.Now
            });
            await db.SaveChangesAsync();
            return true;
        }
        catch (Exception ex)
        {
            SetError(ex);
            return false;
        }
        finally
        {
            _gate.Release();
        }
    }

    public static async Task<bool> DeleteWorkoutExerciseAsync(Guid workoutId, Guid workoutExerciseId)
    {
        await EnsureInitializedAsync();
        await _gate.WaitAsync();
        try
        {
            await using var db = new AlePulseDbContext(CreateOptions());

            var link = await db.WorkoutExercises
                .FirstOrDefaultAsync(we => we.Id == workoutExerciseId && we.WorkoutId == workoutId);
            if (link == null) return false;

            db.WorkoutExercises.Remove(link);
            await db.SaveChangesAsync();
            return true;
        }
        catch (Exception ex)
        {
            SetError(ex);
            return false;
        }
        finally
        {
            _gate.Release();
        }
    }

    public static async Task<bool> UpdateWorkoutExerciseAsync(Guid workoutId, Guid exerciseId, int sets, int repetitions, decimal weight, int restSeconds)
    {
        await EnsureInitializedAsync();
        await _gate.WaitAsync();
        try
        {
            await using var db = new AlePulseDbContext(CreateOptions());

            var link = await db.WorkoutExercises
                .FirstOrDefaultAsync(we => we.WorkoutId == workoutId && we.ExerciseId == exerciseId);
            if (link == null) return false;

            link.Sets = sets;
            link.Repetitions = repetitions;
            link.Weight = weight;
            link.RestSeconds = restSeconds;
            link.UpdatedAt = DateTime.Now;
            await db.SaveChangesAsync();
            return true;
        }
        catch (Exception ex)
        {
            SetError(ex);
            return false;
        }
        finally
        {
            _gate.Release();
        }
    }

    public static async Task<bool> ReorderExercisesAsync(Guid workoutId, List<Guid> exerciseIds)
    {
        await EnsureInitializedAsync();
        await _gate.WaitAsync();
        try
        {
            await using var db = new AlePulseDbContext(CreateOptions());

            var links = await db.WorkoutExercises
                .Where(we => we.WorkoutId == workoutId)
                .ToListAsync();
            var byId = links.ToDictionary(we => we.Id);

            for (int i = 0; i < exerciseIds.Count; i++)
            {
                if (byId.TryGetValue(exerciseIds[i], out var link))
                {
                    link.Order = i;
                    link.UpdatedAt = DateTime.Now;
                }
            }

            await db.SaveChangesAsync();
            return true;
        }
        catch (Exception ex)
        {
            SetError(ex);
            return false;
        }
        finally
        {
            _gate.Release();
        }
    }

    public static async Task<List<ExerciseDto>> GetExercisesAsync()
    {
        await EnsureInitializedAsync();
        await _gate.WaitAsync();
        try
        {
            await using var db = new AlePulseDbContext(CreateOptions());

            var exercises = await db.Exercises
                .Include(e => e.Medias)
                .Where(e => e.IsActive)
                .OrderBy(e => e.Name)
                .ToListAsync();

            return exercises.Select(MapExercise).ToList();
        }
        catch (Exception ex)
        {
            SetError(ex);
            return new List<ExerciseDto>();
        }
        finally
        {
            _gate.Release();
        }
    }

    public static async Task<ExerciseDto?> CreateExerciseAsync(string name)
    {
        await EnsureInitializedAsync();
        await _gate.WaitAsync();
        try
        {
            await using var db = new AlePulseDbContext(CreateOptions());

            var exercise = new Exercise
            {
                Name = name,
                Description = string.Empty,
                PrimaryMuscleGroup = "Personalizado",
                SecondaryMuscleGroup = string.Empty,
                Equipment = string.Empty,
                Difficulty = "Intermediário",
                Instructions = string.Empty,
                Breathing = string.Empty,
                CommonMistakes = string.Empty,
                Tips = string.Empty,
                IsOfficial = false,
                CreatedAt = DateTime.Now,
                UpdatedAt = DateTime.Now
            };

            db.Exercises.Add(exercise);
            await db.SaveChangesAsync();
            return MapExercise(exercise);
        }
        catch (Exception ex)
        {
            SetError(ex);
            return null;
        }
        finally
        {
            _gate.Release();
        }
    }

    public static async Task<bool> DeleteExerciseAsync(Guid exerciseId)
    {
        await EnsureInitializedAsync();
        await _gate.WaitAsync();
        try
        {
            await using var db = new AlePulseDbContext(CreateOptions());

            var exercise = await db.Exercises
                .FirstOrDefaultAsync(e => e.Id == exerciseId);
            if (exercise == null) return false;

            exercise.IsActive = false;
            exercise.UpdatedAt = DateTime.Now;
            await db.SaveChangesAsync();
            return true;
        }
        catch (Exception ex)
        {
            SetError(ex);
            return false;
        }
        finally
        {
            _gate.Release();
        }
    }

    public static async Task<List<ExerciseSetDto>> GetHistoryAsync(Guid exerciseId)
    {
        await EnsureInitializedAsync();
        await _gate.WaitAsync();
        try
        {
            await using var db = new AlePulseDbContext(CreateOptions());
            var userId = await GetLocalUserIdAsync(db);

            var sets = await db.ExerciseSets
                .Where(s => s.ExerciseId == exerciseId
                         && s.WorkoutSession.UserId == userId
                         && s.CompletedAt != null)
                .OrderBy(s => s.CompletedAt)
                .ToListAsync();

            return sets
                .Select(s => new ExerciseSetDto
                {
                    Id = s.Id,
                    SetNumber = s.SetNumber,
                    Weight = s.Weight,
                    Repetitions = s.Repetitions,
                    CompletedAt = s.CompletedAt!.Value
                })
                .ToList();
        }
        catch (Exception ex)
        {
            SetError(ex);
            return new List<ExerciseSetDto>();
        }
        finally
        {
            _gate.Release();
        }
    }

    public static async Task<List<Guid>> GetCompletedExercisesTodayAsync(Guid workoutId)
    {
        await EnsureInitializedAsync();
        await _gate.WaitAsync();
        try
        {
            await using var db = new AlePulseDbContext(CreateOptions());
            var userId = await GetLocalUserIdAsync(db);

            var sets = await db.ExerciseSets
                .Where(s => s.WorkoutSession.UserId == userId
                         && s.WorkoutSession.WorkoutId == workoutId
                         && s.CompletedAt != null)
                .ToListAsync();

            var today = DateTime.Today;
            return sets
                .Where(s => s.CompletedAt!.Value.Date == today)
                .Select(s => s.ExerciseId)
                .Distinct()
                .ToList();
        }
        catch (Exception ex)
        {
            SetError(ex);
            return new List<Guid>();
        }
        finally
        {
            _gate.Release();
        }
    }

    public static async Task<bool> LogSetAsync(Guid workoutId, Guid exerciseId, int setNumber, decimal weight, int repetitions)
    {
        await EnsureInitializedAsync();
        await _gate.WaitAsync();
        try
        {
            await using var db = new AlePulseDbContext(CreateOptions());
            var userId = await GetLocalUserIdAsync(db);

            var sessions = await db.WorkoutSessions
                .Where(s => s.UserId == userId && s.WorkoutId == workoutId)
                .ToListAsync();

            var today = DateTime.Today;
            var session = sessions.FirstOrDefault(s => s.StartedAt.Date == today);

            if (session == null)
            {
                session = new WorkoutSession
                {
                    UserId = userId,
                    WorkoutId = workoutId,
                    StartedAt = DateTime.Now,
                    Status = SessionStatus.InProgress,
                    CreatedAt = DateTime.Now,
                    UpdatedAt = DateTime.Now
                };
                db.WorkoutSessions.Add(session);
                await db.SaveChangesAsync();
            }

            var link = await db.WorkoutExercises
                .FirstOrDefaultAsync(we => we.WorkoutId == workoutId && we.ExerciseId == exerciseId);

            db.ExerciseSets.Add(new ExerciseSet
            {
                WorkoutSessionId = session.Id,
                ExerciseId = exerciseId,
                SetNumber = setNumber,
                Weight = weight,
                Repetitions = repetitions,
                RestSeconds = link?.RestSeconds ?? 0,
                CompletedAt = DateTime.Now,
                IsCompleted = true,
                CreatedAt = DateTime.Now,
                UpdatedAt = DateTime.Now
            });
            await db.SaveChangesAsync();
            return true;
        }
        catch (Exception ex)
        {
            SetError(ex);
            return false;
        }
        finally
        {
            _gate.Release();
        }
    }

    public static async Task<bool> UpdateSetAsync(Guid setId, int setNumber, decimal weight, int repetitions)
    {
        await EnsureInitializedAsync();
        await _gate.WaitAsync();
        try
        {
            await using var db = new AlePulseDbContext(CreateOptions());
            var userId = await GetLocalUserIdAsync(db);

            var set = await db.ExerciseSets
                .Include(s => s.WorkoutSession)
                .FirstOrDefaultAsync(s => s.Id == setId && s.WorkoutSession.UserId == userId);
            if (set == null) return false;

            set.SetNumber = setNumber;
            set.Weight = weight;
            set.Repetitions = repetitions;
            set.UpdatedAt = DateTime.Now;
            await db.SaveChangesAsync();
            return true;
        }
        catch (Exception ex)
        {
            SetError(ex);
            return false;
        }
        finally
        {
            _gate.Release();
        }
    }

    public static async Task<bool> DeleteSetAsync(Guid setId)
    {
        await EnsureInitializedAsync();
        await _gate.WaitAsync();
        try
        {
            await using var db = new AlePulseDbContext(CreateOptions());
            var userId = await GetLocalUserIdAsync(db);

            var set = await db.ExerciseSets
                .Include(s => s.WorkoutSession)
                .FirstOrDefaultAsync(s => s.Id == setId && s.WorkoutSession.UserId == userId);
            if (set == null) return false;

            db.ExerciseSets.Remove(set);
            await db.SaveChangesAsync();
            return true;
        }
        catch (Exception ex)
        {
            SetError(ex);
            return false;
        }
        finally
        {
            _gate.Release();
        }
    }

    public static async Task<ProfileDto?> GetMyProfileAsync()
    {
        await EnsureInitializedAsync();
        await _gate.WaitAsync();
        try
        {
            await using var db = new AlePulseDbContext(CreateOptions());

            var user = await db.Users
                .Include(u => u.Profile)
                .OrderBy(u => u.CreatedAt)
                .FirstOrDefaultAsync();
            if (user == null) return null;

            var profile = user.Profile;
            return new ProfileDto
            {
                Name = user.Name,
                Email = user.Email,
                Weight = profile == null || profile.Weight == 0 ? null : profile.Weight,
                Height = profile == null || profile.Height == 0 ? null : profile.Height,
                TrainingGoal = profile == null || string.IsNullOrEmpty(profile.TrainingGoal) ? null : profile.TrainingGoal
            };
        }
        catch (Exception ex)
        {
            SetError(ex);
            return null;
        }
        finally
        {
            _gate.Release();
        }
    }

    public static async Task<bool> UpdateProfileAsync(string name, string email, decimal? weight, decimal? height, string? goal)
    {
        await EnsureInitializedAsync();
        await _gate.WaitAsync();
        try
        {
            await using var db = new AlePulseDbContext(CreateOptions());

            var user = await db.Users
                .Include(u => u.Profile)
                .OrderBy(u => u.CreatedAt)
                .FirstOrDefaultAsync();
            if (user == null) return false;

            user.Name = name;
            user.Email = email;
            user.UpdatedAt = DateTime.Now;

            var profile = user.Profile;
            if (profile == null)
            {
                profile = new UserProfile
                {
                    UserId = user.Id,
                    BirthDate = DateTime.Now.Date,
                    Sex = Sex.Other,
                    ExperienceLevel = string.Empty,
                    TrainingGoal = goal ?? string.Empty,
                    TrainingFrequency = 0,
                    ExerciseRepresentationPreference = ExerciseRepresentation.Neutral,
                    Weight = weight ?? 0,
                    Height = height ?? 0,
                    CreatedAt = DateTime.Now,
                    UpdatedAt = DateTime.Now
                };
                db.UserProfiles.Add(profile);
            }
            else
            {
                profile.Weight = weight ?? 0;
                profile.Height = height ?? 0;
                profile.TrainingGoal = goal ?? string.Empty;
                profile.UpdatedAt = DateTime.Now;
            }

            await db.SaveChangesAsync();
            return true;
        }
        catch (Exception ex)
        {
            SetError(ex);
            return false;
        }
        finally
        {
            _gate.Release();
        }
    }

    private static ExerciseDto MapExercise(Exercise exercise)
    {
        return new ExerciseDto
        {
            Id = exercise.Id,
            Name = exercise.Name,
            Medias = exercise.Medias
                .OrderBy(m => m.SortOrder)
                .Select(m => new ExerciseMediaDto
                {
                    Id = m.Id,
                    Url = m.Url
                })
                .ToList()
        };
    }

    public static Task LogoutAsync()
    {
        CrashReportService.AddBreadcrumb("Logout (sistema local)");
        return Task.CompletedTask;
    }

    public static string GetAbsoluteUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return string.Empty;
        }
        if (url.StartsWith("http"))
        {
            return url;
        }
        return "https://alepulse-api.onrender.com" + url;
    }

    public static Microsoft.Maui.Controls.ImageSource GetMediaImageSource(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return "photo_icon.png";
        }
        if (!url.StartsWith("http") && File.Exists(url))
        {
            return Microsoft.Maui.Controls.ImageSource.FromFile(url);
        }
        return Microsoft.Maui.Controls.ImageSource.FromUri(new Uri(GetAbsoluteUrl(url)));
    }

    public static async Task<bool> ChangePasswordAsync(string currentPassword, string newPassword)
    {
        await InitializeAsync();
        try
        {
            await using var db = new AlePulseDbContext(CreateOptions());
            var user = await db.Users.OrderBy(u => u.CreatedAt).FirstAsync();
            if (!string.IsNullOrEmpty(user.PasswordHash))
            {
                var hashAtual = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(currentPassword)));
                if (hashAtual != user.PasswordHash)
                {
                    LastError = "Senha atual incorreta.";
                    return false;
                }
            }
            user.PasswordHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(newPassword)));
            user.UpdatedAt = DateTime.Now;
            await db.SaveChangesAsync();
            CrashReportService.AddBreadcrumb("Senha alterada");
            return true;
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            CrashReportService.LogException("LocalDatabase.ChangePasswordAsync", ex);
            return false;
        }
    }

    public static async Task<bool> UploadExerciseImageAsync(Guid exerciseId, Microsoft.Maui.Storage.FileResult file)
    {
        await InitializeAsync();
        try
        {
            var pasta = Path.Combine(FileSystem.AppDataDirectory, "media");
            Directory.CreateDirectory(pasta);
            var extensao = Path.GetExtension(file.FileName);
            if (string.IsNullOrEmpty(extensao))
            {
                extensao = ".png";
            }
            var caminho = Path.Combine(pasta, exerciseId + extensao);
            using (var origem = await file.OpenReadAsync())
            using (var destino = File.Create(caminho))
            {
                await origem.CopyToAsync(destino);
            }
            await using var db = new AlePulseDbContext(CreateOptions());
            var antigas = await db.ExerciseMedias.Where(m => m.ExerciseId == exerciseId).ToListAsync();
            db.ExerciseMedias.RemoveRange(antigas);
            db.ExerciseMedias.Add(new ExerciseMedia
            {
                ExerciseId = exerciseId,
                MediaType = MediaType.Image,
                Representation = ExerciseRepresentation.Neutral,
                Url = caminho,
                SortOrder = 0,
                CreatedAt = DateTime.Now,
                UpdatedAt = DateTime.Now
            });
            await db.SaveChangesAsync();
            CrashReportService.AddBreadcrumb("Imagem de exercicio salva localmente");
            return true;
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            CrashReportService.LogException("LocalDatabase.UploadExerciseImageAsync", ex);
            return false;
        }
    }

    public static Task<bool> CreateWorkoutAsync(string name, string? description)
    {
        return CreateProgramAsync(name, description ?? string.Empty);
    }

    public static async Task<string?> ExportDatabaseAsync()
    {
        await EnsureInitializedAsync();
        await _gate.WaitAsync();
        try
        {
            var dbTemp = Path.Combine(FileSystem.CacheDirectory, "alepulse-export.db");
            var zipTemp = Path.Combine(FileSystem.CacheDirectory, "alepulse-export.zip");
            await using (var db = new AlePulseDbContext(CreateOptions()))
            {
                await db.Database.ExecuteSqlAsync($"PRAGMA wal_checkpoint(TRUNCATE)");
            }
            File.Copy(DbPath, dbTemp, true);
            if (File.Exists(zipTemp))
            {
                File.Delete(zipTemp);
            }
            using (var zip = System.IO.Compression.ZipFile.Open(zipTemp, System.IO.Compression.ZipArchiveMode.Create))
            {
                var entradaDb = zip.CreateEntry("alepulse.db", System.IO.Compression.CompressionLevel.Optimal);
                using (var fonteDb = File.OpenRead(dbTemp))
                using (var fluxoDb = entradaDb.Open())
                {
                    fonteDb.CopyTo(fluxoDb);
                }
                var pastaMedia = Path.Combine(FileSystem.AppDataDirectory, "media");
                if (Directory.Exists(pastaMedia))
                {
                    foreach (var f in Directory.GetFiles(pastaMedia))
                    {
                        var entradaMedia = zip.CreateEntry("media/" + Path.GetFileName(f), System.IO.Compression.CompressionLevel.Optimal);
                        using (var fonteM = File.OpenRead(f))
                        using (var fluxoM = entradaMedia.Open())
                        {
                            fonteM.CopyTo(fluxoM);
                        }
                    }
                }
            }
            File.Delete(dbTemp);
            CrashReportService.AddBreadcrumb("Backup zip gerado para exportacao");
            return zipTemp;
        }
        catch (Exception ex)
        {
            SetError(ex);
            return null;
        }
        finally
        {
            _gate.Release();
        }
    }

    public static async Task<bool> ImportDatabaseAsync(string arquivoOrigem)
    {
        if (!File.Exists(arquivoOrigem))
        {
            LastError = "Arquivo de backup nao encontrado.";
            return false;
        }
        var eZip = false;
        using (var cabecalho = File.OpenRead(arquivoOrigem))
        {
            var b1 = cabecalho.ReadByte();
            var b2 = cabecalho.ReadByte();
            if (b1 == 0x50 && b2 == 0x4B)
            {
                eZip = true;
            }
        }
        if (!eZip)
        {
            return await ImportDatabaseCoreAsync(arquivoOrigem);
        }
        var pastaStaging = Path.Combine(FileSystem.CacheDirectory, "backup-media");
        var dbExtraido = arquivoOrigem + ".restaurar";
        try
        {
            using (var zip = System.IO.Compression.ZipFile.OpenRead(arquivoOrigem))
            {
                var entradaDb = zip.Entries.FirstOrDefault(z => z.FullName == "alepulse.db");
                if (entradaDb is null)
                {
                    LastError = "O arquivo .zip nao contem alepulse.db e nao e um backup valido do AlePulse.";
                    return false;
                }
                using (var fluxoZip = entradaDb.Open())
                using (var saidaZip = File.Create(dbExtraido))
                {
                    await fluxoZip.CopyToAsync(saidaZip);
                }
                if (Directory.Exists(pastaStaging))
                {
                    Directory.Delete(pastaStaging, true);
                }
                Directory.CreateDirectory(pastaStaging);
                foreach (var m in zip.Entries.Where(z => z.FullName.StartsWith("media/") && z.Length > 0))
                {
                    var nomeSeguro = Path.GetFileName(m.FullName);
                    if (string.IsNullOrEmpty(nomeSeguro))
                    {
                        continue;
                    }
                    using (var fluxoM = m.Open())
                    using (var saidaM = File.Create(Path.Combine(pastaStaging, nomeSeguro)))
                    {
                        fluxoM.CopyTo(saidaM);
                    }
                }
            }
            var okRestaurar = await ImportDatabaseCoreAsync(dbExtraido);
            File.Delete(dbExtraido);
            if (!okRestaurar)
            {
                return false;
            }
            try
            {
                var pastaMedia = Path.Combine(FileSystem.AppDataDirectory, "media");
                Directory.CreateDirectory(pastaMedia);
                foreach (var f in Directory.GetFiles(pastaStaging))
                {
                    File.Copy(f, Path.Combine(pastaMedia, Path.GetFileName(f)), true);
                }
                Directory.Delete(pastaStaging, true);
                CrashReportService.AddBreadcrumb("Backup zip restaurado com imagens");
            }
            catch (Exception exMedia)
            {
                CrashReportService.LogException("LocalDatabase.RestaurarImagens", exMedia);
            }
            return true;
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            CrashReportService.LogException("LocalDatabase.ImportDatabaseAsync", ex);
            return false;
        }
    }

    private static async Task<bool> ImportDatabaseCoreAsync(string arquivoOrigem)
    {
        await EnsureInitializedAsync();
        var alvo = DbPath;
        var backupAnterior = alvo + ".bak";
        var pendente = alvo + ".import";
        if (!File.Exists(arquivoOrigem))
        {
            LastError = "Arquivo de backup nao encontrado.";
            return false;
        }
        await _gate.WaitAsync();
        try
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            await using (var db = new AlePulseDbContext(CreateOptions()))
            {
                await db.Database.ExecuteSqlAsync($"PRAGMA wal_checkpoint(TRUNCATE)");
            }
            File.Copy(alvo, backupAnterior, true);
            File.Copy(arquivoOrigem, pendente, true);
            try
            {
                var opcoes = new DbContextOptionsBuilder<AlePulseDbContext>()
                    .UseSqlite($"Data Source={pendente}")
                    .Options;
                await using (var teste = new AlePulseDbContext(opcoes))
                {
                    await teste.Users.AnyAsync();
                }
            }
            catch
            {
                File.Delete(pendente);
                File.Delete(backupAnterior);
                LastError = "Arquivo escolhido nao e um backup valido do AlePulse.";
                return false;
            }
            File.Delete(alvo + "-wal");
            File.Delete(alvo + "-shm");
            File.Delete(alvo);
            File.Copy(pendente, alvo);
            File.Delete(pendente);
            File.Delete(backupAnterior);
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            CrashReportService.AddBreadcrumb("Backup restaurado com sucesso");
            return true;
        }
        catch (Exception ex)
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (File.Exists(backupAnterior))
            {
                try
                {
                    File.Delete(alvo + "-wal");
                    File.Delete(alvo + "-shm");
                    File.Delete(alvo);
                    File.Copy(backupAnterior, alvo);
                    Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
                    File.Delete(backupAnterior);
                }
                catch
                {
                }
            }
            SetError(ex);
            return false;
        }
        finally
        {
            _gate.Release();
        }
    }

    public static async Task<string?> ImportFromServerAsync(string email, string password)
    {
        await EnsureInitializedAsync();
        try
        {
            var opcoesJson = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
            using var cliente = new HttpClient { BaseAddress = new Uri("https://alepulse-api.onrender.com"), Timeout = TimeSpan.FromSeconds(120) };

            var respostaLogin = await cliente.PostAsJsonAsync("/api/Users/login", new { email, password });
            if (!respostaLogin.IsSuccessStatusCode)
            {
                LastError = respostaLogin.StatusCode == System.Net.HttpStatusCode.Unauthorized
                    ? "Credenciais invalidas. Use o e-mail e a senha do app antigo."
                    : "O servidor recusou o login (codigo " + (int)respostaLogin.StatusCode + ").";
                return null;
            }
            var login = await respostaLogin.Content.ReadFromJsonAsync<ImportLoginResponse>(opcoesJson);
            var token = login?.Token;
            if (string.IsNullOrEmpty(token))
            {
                LastError = "O servidor nao devolveu o token de acesso.";
                return null;
            }
            cliente.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

            var respostaExercicios = await cliente.GetAsync("/api/Exercises");
            respostaExercicios.EnsureSuccessStatusCode();
            var exercicios = await respostaExercicios.Content.ReadFromJsonAsync<List<ImportExerciseDto>>(opcoesJson) ?? new List<ImportExerciseDto>();

            var respostaPerfil = await cliente.GetAsync("/api/Users/me");
            respostaPerfil.EnsureSuccessStatusCode();
            var perfil = await respostaPerfil.Content.ReadFromJsonAsync<ImportProfileDto>(opcoesJson);

            var respostaFichas = await cliente.GetAsync("/api/WorkoutPrograms");
            respostaFichas.EnsureSuccessStatusCode();
            var fichas = await respostaFichas.Content.ReadFromJsonAsync<List<ImportProgramDto>>(opcoesJson) ?? new List<ImportProgramDto>();

            var detalhesFichas = new List<ImportProgramDto>();
            foreach (var ficha in fichas)
            {
                var respostaFicha = await cliente.GetAsync("/api/WorkoutPrograms/" + ficha.Id);
                respostaFicha.EnsureSuccessStatusCode();
                var detalheFicha = await respostaFicha.Content.ReadFromJsonAsync<ImportProgramDto>(opcoesJson);
                if (detalheFicha is not null) detalhesFichas.Add(detalheFicha);
            }

            var exerciciosNosTreinos = detalhesFichas
                .SelectMany(f => f.Workouts ?? new List<ImportWorkoutInfoDto>())
                .SelectMany(t => t.Exercises ?? new List<ImportWorkoutExerciseDto>())
                .Select(l => l.ExerciseId)
                .Distinct()
                .ToList();

            var historicos = new Dictionary<Guid, List<ImportSetDto>>();
            foreach (var exercicioId in exerciciosNosTreinos)
            {
                var respostaHistorico = await cliente.GetAsync("/api/History/" + exercicioId);
                respostaHistorico.EnsureSuccessStatusCode();
                var series = await respostaHistorico.Content.ReadFromJsonAsync<List<ImportSetDto>>(opcoesJson) ?? new List<ImportSetDto>();
                historicos[exercicioId] = series.Where(s => s.IsCompleted && s.CompletedAt.HasValue).ToList();
            }

            CrashReportService.AddBreadcrumb("Importacao do servidor: dados baixados");

            await _gate.WaitAsync();
            try
            {
                await using var db = new AlePulseDbContext(CreateOptions());
                await using var transacao = await db.Database.BeginTransactionAsync();
                var userId = await GetLocalUserIdAsync(db);

                var exerciciosExistentes = new HashSet<Guid>((await db.Exercises.Select(e => e.Id).ToListAsync()));
                var midiasExistentes = new HashSet<Guid>((await db.ExerciseMedias.Select(m => m.Id).ToListAsync()));
                var fichasExistentes = new HashSet<Guid>((await db.WorkoutPrograms.Select(p => p.Id).ToListAsync()));
                var treinosExistentes = new HashSet<Guid>((await db.Workouts.Select(w => w.Id).ToListAsync()));
                var ligacoesExistentes = new HashSet<Guid>((await db.WorkoutExercises.Select(l => l.Id).ToListAsync()));
                var sessoesExistentes = await db.WorkoutSessions.ToListAsync();
                var seriesExistentes = new HashSet<Guid>((await db.ExerciseSets.Select(s => s.Id).ToListAsync()));

                var contExercicios = 0;
                var contMidias = 0;
                var contFichas = 0;
                var contTreinos = 0;
                var contLigacoes = 0;
                var contSessoes = 0;
                var contSeries = 0;

                var mapaExercicioTreino = new Dictionary<Guid, Guid>();

                foreach (var exercicio in exercicios)
                {
                    if (!exerciciosExistentes.Contains(exercicio.Id))
                    {
                        db.Exercises.Add(new Exercise
                        {
                            Id = exercicio.Id,
                            Name = exercicio.Name ?? string.Empty,
                            Description = exercicio.Description ?? string.Empty,
                            PrimaryMuscleGroup = exercicio.PrimaryMuscleGroup ?? string.Empty,
                            SecondaryMuscleGroup = exercicio.SecondaryMuscleGroup ?? string.Empty,
                            Equipment = exercicio.Equipment ?? string.Empty,
                            Difficulty = exercicio.Difficulty ?? string.Empty,
                            Instructions = exercicio.Instructions ?? string.Empty,
                            Breathing = exercicio.Breathing ?? string.Empty,
                            CommonMistakes = exercicio.CommonMistakes ?? string.Empty,
                            Tips = exercicio.Tips ?? string.Empty,
                            IsOfficial = exercicio.IsOfficial,
                            CreatedAt = DateTime.Now,
                            UpdatedAt = DateTime.Now
                        });
                        exerciciosExistentes.Add(exercicio.Id);
                        contExercicios++;
                    }

                    var ordem = 0;
                    foreach (var midia in exercicio.Medias ?? new List<ImportMediaDto>())
                    {
                        if (!midiasExistentes.Contains(midia.Id))
                        {
                            db.ExerciseMedias.Add(new ExerciseMedia
                            {
                                Id = midia.Id,
                                ExerciseId = exercicio.Id,
                                MediaType = midia.MediaType,
                                Url = midia.Url ?? string.Empty,
                                SortOrder = ordem,
                                CreatedAt = DateTime.Now,
                                UpdatedAt = DateTime.Now
                            });
                            midiasExistentes.Add(midia.Id);
                            contMidias++;
                        }
                        ordem++;
                    }
                }

                foreach (var ficha in detalhesFichas)
                {
                    if (!fichasExistentes.Contains(ficha.Id))
                    {
                        db.WorkoutPrograms.Add(new WorkoutProgram
                        {
                            Id = ficha.Id,
                            UserId = userId,
                            Name = ficha.Name ?? string.Empty,
                            Description = ficha.Description ?? string.Empty,
                            CreatedAt = DateTime.Now,
                            UpdatedAt = DateTime.Now
                        });
                        fichasExistentes.Add(ficha.Id);
                        contFichas++;
                    }

                    foreach (var treino in ficha.Workouts ?? new List<ImportWorkoutInfoDto>())
                    {
                        if (!treinosExistentes.Contains(treino.Id))
                        {
                            db.Workouts.Add(new Workout
                            {
                                Id = treino.Id,
                                UserId = userId,
                                WorkoutProgramId = ficha.Id,
                                Name = treino.Name ?? string.Empty,
                                Description = treino.Description ?? string.Empty,
                                CreatedAt = DateTime.Now,
                                UpdatedAt = DateTime.Now
                            });
                            treinosExistentes.Add(treino.Id);
                            contTreinos++;
                        }

                        foreach (var ligacao in treino.Exercises ?? new List<ImportWorkoutExerciseDto>())
                        {
                            if (!exerciciosExistentes.Contains(ligacao.ExerciseId) && ligacao.Exercise is not null)
                            {
                                db.Exercises.Add(new Exercise
                                {
                                    Id = ligacao.Exercise.Id,
                                    Name = ligacao.Exercise.Name ?? string.Empty,
                                    Description = ligacao.Exercise.Description ?? string.Empty,
                                    PrimaryMuscleGroup = ligacao.Exercise.PrimaryMuscleGroup ?? string.Empty,
                                    SecondaryMuscleGroup = ligacao.Exercise.SecondaryMuscleGroup ?? string.Empty,
                                    Equipment = ligacao.Exercise.Equipment ?? string.Empty,
                                    Difficulty = ligacao.Exercise.Difficulty ?? string.Empty,
                                    Instructions = ligacao.Exercise.Instructions ?? string.Empty,
                                    Breathing = ligacao.Exercise.Breathing ?? string.Empty,
                                    CommonMistakes = ligacao.Exercise.CommonMistakes ?? string.Empty,
                                    Tips = ligacao.Exercise.Tips ?? string.Empty,
                                    IsOfficial = ligacao.Exercise.IsOfficial,
                                    CreatedAt = DateTime.Now,
                                    UpdatedAt = DateTime.Now
                                });
                                exerciciosExistentes.Add(ligacao.Exercise.Id);
                                contExercicios++;
                            }
                            if (!mapaExercicioTreino.ContainsKey(ligacao.ExerciseId))
                            {
                                mapaExercicioTreino[ligacao.ExerciseId] = treino.Id;
                            }
                            if (!ligacoesExistentes.Contains(ligacao.Id))
                            {
                                db.WorkoutExercises.Add(new WorkoutExercise
                                {
                                    Id = ligacao.Id,
                                    WorkoutId = treino.Id,
                                    ExerciseId = ligacao.ExerciseId,
                                    Order = ligacao.Order,
                                    Sets = ligacao.Sets,
                                    Repetitions = ligacao.Repetitions,
                                    Weight = ligacao.Weight,
                                    RestSeconds = ligacao.RestSeconds,
                                    CreatedAt = DateTime.Now,
                                    UpdatedAt = DateTime.Now
                                });
                                ligacoesExistentes.Add(ligacao.Id);
                                contLigacoes++;
                            }
                        }
                    }
                }

                foreach (var par in historicos)
                {
                    if (!mapaExercicioTreino.TryGetValue(par.Key, out var treinoId)) continue;
                    foreach (var serie in par.Value)
                    {
                        var momento = serie.CompletedAt!.Value.ToLocalTime();
                        var sessao = sessoesExistentes.FirstOrDefault(s => s.WorkoutId == treinoId && s.StartedAt.Date == momento.Date);
                        if (sessao is null)
                        {
                            sessao = new WorkoutSession
                            {
                                UserId = userId,
                                WorkoutId = treinoId,
                                StartedAt = momento.Date.AddHours(12),
                                Status = SessionStatus.InProgress,
                                CreatedAt = DateTime.Now,
                                UpdatedAt = DateTime.Now
                            };
                            db.WorkoutSessions.Add(sessao);
                            sessoesExistentes.Add(sessao);
                            contSessoes++;
                        }
                        if (!seriesExistentes.Contains(serie.Id))
                        {
                            db.ExerciseSets.Add(new ExerciseSet
                            {
                                Id = serie.Id,
                                WorkoutSessionId = sessao.Id,
                                ExerciseId = par.Key,
                                SetNumber = serie.SetNumber,
                                Weight = serie.Weight,
                                Repetitions = serie.Repetitions,
                                RestSeconds = serie.RestSeconds,
                                CompletedAt = momento,
                                IsCompleted = true,
                                CreatedAt = DateTime.Now,
                                UpdatedAt = DateTime.Now
                            });
                            seriesExistentes.Add(serie.Id);
                            contSeries++;
                        }
                    }
                }

                if (perfil is not null)
                {
                    var usuario = await db.Users
                        .Include(u => u.Profile)
                        .OrderBy(u => u.CreatedAt)
                        .FirstOrDefaultAsync();
                    if (usuario is not null)
                    {
                        if (!string.IsNullOrWhiteSpace(perfil.Name)) usuario.Name = perfil.Name;
                        if (!string.IsNullOrWhiteSpace(perfil.Email)) usuario.Email = perfil.Email;
                        usuario.UpdatedAt = DateTime.Now;
                        if (usuario.Profile is null)
                        {
                            db.UserProfiles.Add(new UserProfile
                            {
                                UserId = usuario.Id,
                                BirthDate = DateTime.Now.Date,
                                Sex = Sex.Other,
                                ExperienceLevel = string.Empty,
                                TrainingGoal = perfil.TrainingGoal ?? string.Empty,
                                TrainingFrequency = 0,
                                ExerciseRepresentationPreference = ExerciseRepresentation.Neutral,
                                Weight = perfil.Weight ?? 0,
                                Height = perfil.Height ?? 0,
                                CreatedAt = DateTime.Now,
                                UpdatedAt = DateTime.Now
                            });
                        }
                        else
                        {
                            usuario.Profile.Weight = perfil.Weight ?? usuario.Profile.Weight;
                            usuario.Profile.Height = perfil.Height ?? usuario.Profile.Height;
                            usuario.Profile.TrainingGoal = perfil.TrainingGoal ?? usuario.Profile.TrainingGoal;
                            usuario.Profile.UpdatedAt = DateTime.Now;
                        }
                    }
                }

                await db.SaveChangesAsync();
                await transacao.CommitAsync();

                var resumo = $"{contFichas} ficha(s), {contTreinos} treino(s), {contExercicios} exercicio(s), {contMidias} midia(s), {contSessoes} sessao(oes) e {contSeries} serie(s)";
                CrashReportService.AddBreadcrumb("Importacao do servidor concluida: " + resumo);
                if (contFichas + contTreinos + contExercicios + contMidias + contSessoes + contSeries == 0)
                {
                    return "Nada novo para importar - os dados do servidor ja estao no app.";
                }
                return resumo + " importados.";
            }
            finally
            {
                _gate.Release();
            }
        }
        catch (Exception ex)
        {
            SetError(ex);
            return null;
        }
    }

    private class ImportLoginResponse
    {
        public string? Token { get; set; }
    }

    private class ImportMediaDto
    {
        public Guid Id { get; set; }
        public MediaType MediaType { get; set; }
        public string? Url { get; set; }
    }

    private class ImportExerciseDto
    {
        public Guid Id { get; set; }
        public string? Name { get; set; }
        public string? Description { get; set; }
        public string? PrimaryMuscleGroup { get; set; }
        public string? SecondaryMuscleGroup { get; set; }
        public string? Equipment { get; set; }
        public string? Difficulty { get; set; }
        public string? Instructions { get; set; }
        public string? Breathing { get; set; }
        public string? CommonMistakes { get; set; }
        public string? Tips { get; set; }
        public bool IsOfficial { get; set; }
        public List<ImportMediaDto>? Medias { get; set; }
    }

    private class ImportWorkoutExerciseDto
    {
        public Guid Id { get; set; }
        public Guid ExerciseId { get; set; }
        public ImportExerciseDto? Exercise { get; set; }
        public int Sets { get; set; }
        public int Repetitions { get; set; }
        public decimal Weight { get; set; }
        public int RestSeconds { get; set; }
        public int Order { get; set; }
    }

    private class ImportWorkoutInfoDto
    {
        public Guid Id { get; set; }
        public string? Name { get; set; }
        public string? Description { get; set; }
        public List<ImportWorkoutExerciseDto>? Exercises { get; set; }
    }

    private class ImportProgramDto
    {
        public Guid Id { get; set; }
        public string? Name { get; set; }
        public string? Description { get; set; }
        public List<ImportWorkoutInfoDto>? Workouts { get; set; }
    }

    private class ImportSetDto
    {
        public Guid Id { get; set; }
        public Guid WorkoutSessionId { get; set; }
        public Guid ExerciseId { get; set; }
        public int SetNumber { get; set; }
        public decimal Weight { get; set; }
        public int Repetitions { get; set; }
        public int RestSeconds { get; set; }
        public DateTime? CompletedAt { get; set; }
        public bool IsCompleted { get; set; }
    }

    private class ImportProfileDto
    {
        public string? Name { get; set; }
        public string? Email { get; set; }
        public decimal? Weight { get; set; }
        public decimal? Height { get; set; }
        public string? TrainingGoal { get; set; }
    }
}
