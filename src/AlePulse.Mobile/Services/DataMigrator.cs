using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AlePulse.Domain.Entities;
using AlePulse.Domain.Enums;
using AlePulse.Infrastructure.Persistence;
using AlePulse.Mobile.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Maui.Storage;

namespace AlePulse.Mobile.Services;

public static class DataMigrator
{
    private const string ImportDoneKey = "alepulse_import_done";

    private static readonly SemaphoreSlim _gate = new(1, 1);

    public static async Task<MigrationResult> RunIfNeededAsync()
    {
        await _gate.WaitAsync();
        try
        {
            return await RunCoreAsync();
        }
        finally
        {
            _gate.Release();
        }
    }

    private static async Task<MigrationResult> RunCoreAsync()
    {
        var result = new MigrationResult();

        if (Preferences.Get(ImportDoneKey, false))
        {
            result.Success = true;
            result.Message = "Importação já concluída anteriormente.";
            return result;
        }

        await LocalDatabase.InitializeAsync();

        var hasSession = await ApiService.IsUserLoggedInAsync();
        if (!hasSession)
        {
            result.Message = "Sem sessão no servidor. Faça login uma vez para permitir a importação.";
            return result;
        }

        Guid userId;
        await using (var db = new AlePulseDbContext(LocalDatabase.CreateOptions()))
        {
            userId = await db.Users
                .OrderBy(u => u.CreatedAt)
                .Select(u => u.Id)
                .FirstAsync();

            var hasLocalData = await db.Exercises.AnyAsync()
                || await db.WorkoutPrograms.AnyAsync(p => p.UserId == userId);

            if (hasLocalData)
            {
                result.Message = "O banco local já possui dados; importação automática ignorada.";
                return result;
            }
        }

        var errStart = ApiService.LastError;

        var profile = await ApiService.GetMyProfileAsync();
        if (profile == null || ApiService.LastError != errStart)
        {
            result.Message = ApiService.LastError ?? "Servidor indisponível para o perfil.";
            return result;
        }

        var programs = await ApiService.GetProgramsAsync();
        if (ApiService.LastError != errStart)
        {
            result.Message = ApiService.LastError ?? "Servidor indisponível ao baixar programas.";
            return result;
        }

        var exercises = await ApiService.GetExercisesAsync();
        if (ApiService.LastError != errStart)
        {
            result.Message = ApiService.LastError ?? "Servidor indisponível ao baixar exercícios.";
            return result;
        }

        var workoutIds = programs
            .SelectMany(p => p.Workouts ?? new List<WorkoutDto>())
            .Select(w => w.Id)
            .Distinct()
            .ToList();

        var details = new Dictionary<Guid, WorkoutDetailDto>();
        foreach (var workoutId in workoutIds)
        {
            var detail = await ApiService.GetWorkoutByIdAsync(workoutId);
            if (detail != null)
            {
                details[workoutId] = detail;
            }
        }
        if (ApiService.LastError != errStart)
        {
            result.Message = ApiService.LastError ?? "Servidor indisponível ao baixar os treinos.";
            return result;
        }

        var history = new Dictionary<Guid, List<ExerciseSetDto>>();
        foreach (var exercise in exercises)
        {
            history[exercise.Id] = await ApiService.GetHistoryAsync(exercise.Id);
        }
        if (ApiService.LastError != errStart)
        {
            result.Message = ApiService.LastError ?? "Servidor indisponível ao baixar o histórico.";
            return result;
        }

        var backup = new BackupData
        {
            ExportedAt = DateTime.Now,
            Profile = profile,
            Programs = programs,
            WorkoutDetails = details.Values.ToList(),
            Exercises = exercises,
            History = history
        };

        var backupPath = Path.Combine(FileSystem.AppDataDirectory, "alepulse-backup.json");
        try
        {
            File.WriteAllText(backupPath, JsonSerializer.Serialize(backup));
        }
        catch (Exception ex)
        {
            result.Message = $"Falha ao salvar o backup JSON: {ex.Message}";
            return result;
        }
        result.BackupPath = backupPath;

        var now = DateTime.Now;

        var newExercises = new List<Exercise>();
        var newMedias = new List<ExerciseMedia>();
        var newPrograms = new List<WorkoutProgram>();
        var newWorkouts = new List<Workout>();
        var newLinks = new List<WorkoutExercise>();

        foreach (var exercise in exercises)
        {
            newExercises.Add(new Exercise
            {
                Id = exercise.Id,
                Name = exercise.Name,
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
                CreatedAt = now,
                UpdatedAt = now
            });

            var medias = exercise.Medias ?? new List<ExerciseMediaDto>();
            for (int i = 0; i < medias.Count; i++)
            {
                newMedias.Add(new ExerciseMedia
                {
                    Id = medias[i].Id,
                    ExerciseId = exercise.Id,
                    MediaType = MediaType.Image,
                    Representation = ExerciseRepresentation.Neutral,
                    Url = medias[i].Url,
                    SortOrder = i,
                    CreatedAt = now,
                    UpdatedAt = now
                });
            }
        }

        foreach (var program in programs)
        {
            newPrograms.Add(new WorkoutProgram
            {
                Id = program.Id,
                UserId = userId,
                Name = program.Name,
                Description = program.Description,
                CreatedAt = now,
                UpdatedAt = now
            });

            foreach (var workout in program.Workouts ?? new List<WorkoutDto>())
            {
                newWorkouts.Add(new Workout
                {
                    Id = workout.Id,
                    UserId = userId,
                    WorkoutProgramId = program.Id,
                    Name = workout.Name,
                    Description = workout.Description,
                    CreatedAt = now,
                    UpdatedAt = now
                });

                if (details.TryGetValue(workout.Id, out var detail))
                {
                    foreach (var link in detail.Exercises ?? new List<WorkoutExerciseDto>())
                    {
                        newLinks.Add(new WorkoutExercise
                        {
                            Id = link.Id,
                            WorkoutId = workout.Id,
                            ExerciseId = link.ExerciseId,
                            Order = link.Order,
                            Sets = link.Sets,
                            Repetitions = link.Repetitions,
                            Weight = link.Weight,
                            RestSeconds = link.RestSeconds,
                            CreatedAt = now,
                            UpdatedAt = now
                        });
                    }
                }
            }
        }

        var workoutsWithExercise = new Dictionary<Guid, Guid>();
        foreach (var detail in details.Values)
        {
            foreach (var link in detail.Exercises ?? new List<WorkoutExerciseDto>())
            {
                if (!workoutsWithExercise.ContainsKey(link.ExerciseId))
                {
                    workoutsWithExercise[link.ExerciseId] = detail.Id;
                }
            }
        }

        var restByLink = new Dictionary<(Guid WorkoutId, Guid ExerciseId), int>();
        foreach (var link in newLinks)
        {
            restByLink[(link.WorkoutId, link.ExerciseId)] = link.RestSeconds;
        }

        var firstWorkoutId = workoutIds.Count > 0 ? workoutIds[0] : Guid.Empty;

        var newSessions = new List<WorkoutSession>();
        var newSets = new List<ExerciseSet>();
        var sessionByWorkoutAndDate = new Dictionary<(Guid WorkoutId, DateTime Date), Guid>();
        int skippedSets = 0;

        foreach (var kv in history)
        {
            var exerciseId = kv.Key;

            foreach (var set in kv.Value)
            {
                var setDate = set.CompletedAt.Date;

                Guid targetWorkout;
                if (workoutsWithExercise.TryGetValue(exerciseId, out var candidate))
                {
                    targetWorkout = candidate;
                }
                else if (firstWorkoutId != Guid.Empty)
                {
                    targetWorkout = firstWorkoutId;
                }
                else
                {
                    skippedSets++;
                    continue;
                }

                var sessionKey = (targetWorkout, setDate);
                if (!sessionByWorkoutAndDate.TryGetValue(sessionKey, out var sessionId))
                {
                    sessionId = Guid.NewGuid();
                    sessionByWorkoutAndDate[sessionKey] = sessionId;
                    newSessions.Add(new WorkoutSession
                    {
                        Id = sessionId,
                        UserId = userId,
                        WorkoutId = targetWorkout,
                        StartedAt = setDate.AddHours(12),
                        FinishedAt = null,
                        Status = SessionStatus.Completed,
                        CreatedAt = now,
                        UpdatedAt = now
                    });
                }

                var restSeconds = restByLink.TryGetValue((targetWorkout, exerciseId), out var r) ? r : 0;

                newSets.Add(new ExerciseSet
                {
                    Id = set.Id,
                    WorkoutSessionId = sessionId,
                    ExerciseId = exerciseId,
                    SetNumber = set.SetNumber,
                    Weight = set.Weight,
                    Repetitions = set.Repetitions,
                    RestSeconds = restSeconds,
                    CompletedAt = set.CompletedAt,
                    IsCompleted = true,
                    CreatedAt = now,
                    UpdatedAt = now
                });
            }
        }

        await using (var db = new AlePulseDbContext(LocalDatabase.CreateOptions()))
        {
            db.Exercises.AddRange(newExercises);
            db.ExerciseMedias.AddRange(newMedias);
            db.WorkoutPrograms.AddRange(newPrograms);
            db.Workouts.AddRange(newWorkouts);
            db.WorkoutExercises.AddRange(newLinks);
            db.WorkoutSessions.AddRange(newSessions);
            db.ExerciseSets.AddRange(newSets);
            await db.SaveChangesAsync();

            var localPrograms = await db.WorkoutPrograms.CountAsync(p => p.UserId == userId);
            var localWorkouts = await db.Workouts.CountAsync(w => w.UserId == userId);
            var localLinks = await db.WorkoutExercises.CountAsync(we => we.Workout.UserId == userId);
            var localExercises = await db.Exercises.CountAsync();
            var localMedias = await db.ExerciseMedias.CountAsync();
            var localSets = await db.ExerciseSets.CountAsync(s => s.WorkoutSession.UserId == userId);

            var okPrograms = localPrograms == programs.Count;
            var okWorkouts = localWorkouts == workoutIds.Count;
            var okLinks = localLinks == newLinks.Count;
            var okExercises = localExercises == newExercises.Count;
            var okMedias = localMedias == newMedias.Count;
            var okSets = localSets == newSets.Count;

            if (!(okPrograms && okWorkouts && okLinks && okExercises && okMedias && okSets))
            {
                await WipeAsync(db);

                result.Message = $"Validação por contagem falhou "
                    + $"(p={localPrograms}/{programs.Count} "
                    + $"t={localWorkouts}/{workoutIds.Count} "
                    + $"l={localLinks}/{newLinks.Count} "
                    + $"e={localExercises}/{newExercises.Count} "
                    + $"m={localMedias}/{newMedias.Count} "
                    + $"s={localSets}/{newSets.Count}). Tentará novamente na próxima abertura.";
                return result;
            }
        }

        var profileOk = await LocalDatabase.UpdateProfileAsync(
            profile.Name, profile.Email, profile.Weight, profile.Height, profile.TrainingGoal);

        Preferences.Set(ImportDoneKey, true);

        result.Success = true;
        result.Programs = newPrograms.Count;
        result.Workouts = newWorkouts.Count;
        result.Links = newLinks.Count;
        result.Exercises = newExercises.Count;
        result.Medias = newMedias.Count;
        result.Sets = newSets.Count;
        result.SkippedSets = skippedSets;
        result.Message = $"Importados {newPrograms.Count} programas, {newWorkouts.Count} treinos, "
            + $"{newExercises.Count} exercícios e {newSets.Count} séries.";

        if (skippedSets > 0)
        {
            result.Message += $" ({skippedSets} séries sem treino compatível ficaram de fora)";
        }

        if (!profileOk)
        {
            result.Message += " (perfil não importado)";
        }

        return result;
    }

    private static async Task WipeAsync(AlePulseDbContext db)
    {
        db.ExerciseSets.RemoveRange(await db.ExerciseSets.ToListAsync());
        db.WorkoutSessions.RemoveRange(await db.WorkoutSessions.ToListAsync());
        db.WorkoutExercises.RemoveRange(await db.WorkoutExercises.ToListAsync());
        db.Workouts.RemoveRange(await db.Workouts.ToListAsync());
        db.WorkoutPrograms.RemoveRange(await db.WorkoutPrograms.ToListAsync());
        db.ExerciseMedias.RemoveRange(await db.ExerciseMedias.ToListAsync());
        db.Exercises.RemoveRange(await db.Exercises.ToListAsync());
        await db.SaveChangesAsync();
    }
}

public class MigrationResult
{
    public bool Success { get; set; }
    public string Message { get; set; } = string.Empty;
    public string? BackupPath { get; set; }
    public int Programs { get; set; }
    public int Workouts { get; set; }
    public int Links { get; set; }
    public int Exercises { get; set; }
    public int Medias { get; set; }
    public int Sets { get; set; }
    public int SkippedSets { get; set; }
}

public class BackupData
{
    public DateTime ExportedAt { get; set; }
    public ProfileDto? Profile { get; set; }
    public List<WorkoutProgramDto> Programs { get; set; } = new();
    public List<WorkoutDetailDto> WorkoutDetails { get; set; } = new();
    public List<ExerciseDto> Exercises { get; set; } = new();
    public Dictionary<Guid, List<ExerciseSetDto>> History { get; set; } = new();
}

