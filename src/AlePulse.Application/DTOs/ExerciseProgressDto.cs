using System;
using System.Collections.Generic;

namespace AlePulse.Application.DTOs;

public class ExerciseProgressDto
{
    public Guid ExerciseId { get; set; }
    public string ExerciseName { get; set; } = string.Empty;
    public List<ProgressPointDto> Points { get; set; } = new();
}
