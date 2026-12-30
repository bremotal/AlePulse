using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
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
}

