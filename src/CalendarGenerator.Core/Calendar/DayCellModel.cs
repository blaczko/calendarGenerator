namespace CalendarGenerator.Core.Calendar;

public sealed class DayCellModel
{
    public DateOnly? Date { get; init; }
    public int? DayNumber => Date?.Day;
    public bool IsEmpty => Date is null;
    public bool IsWeekend => Date is { } d && (d.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday);
    public IReadOnlyList<string> NameDays { get; init; } = Array.Empty<string>();
    /// <summary>Catholic holidays — rendered in the same cell line as name days.</summary>
    public IReadOnlyList<string> Holidays { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> Events { get; init; } = Array.Empty<string>();
    public bool HasEvents => Events.Count > 0;

    /// <summary>Holiday labels first, then personal name days (name-day style line).</summary>
    public IReadOnlyList<string> NameDayLine =>
        Holidays.Count == 0 ? NameDays
        : NameDays.Count == 0 ? Holidays
        : Holidays.Concat(NameDays).ToList();
}
