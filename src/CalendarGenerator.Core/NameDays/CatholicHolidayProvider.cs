namespace CalendarGenerator.Core.NameDays;

/// <summary>
/// Main Hungarian Catholic holidays (parancsolt + major movable), shown like name days.
/// </summary>
public static class CatholicHolidayProvider
{
    private static readonly IReadOnlyDictionary<(int Month, int Day), string> FixedHu =
        new Dictionary<(int, int), string>
        {
            [(1, 1)] = "Újév",
            [(1, 6)] = "Vízkereszt",
            [(8, 15)] = "Nagyboldogasszony",
            [(8, 20)] = "Szent István",
            [(11, 1)] = "Mindenszentek",
            [(11, 2)] = "Halottak napja",
            [(12, 8)] = "Szeplőtelen Fogantatás",
            [(12, 25)] = "Karácsony",
            [(12, 26)] = "Karácsony 2. napja"
        };

    private static readonly IReadOnlyDictionary<(int Month, int Day), string> FixedEn =
        new Dictionary<(int, int), string>
        {
            [(1, 1)] = "New Year",
            [(1, 6)] = "Epiphany",
            [(8, 15)] = "Assumption",
            [(8, 20)] = "St. Stephen",
            [(11, 1)] = "All Saints",
            [(11, 2)] = "All Souls",
            [(12, 8)] = "Immaculate Conception",
            [(12, 25)] = "Christmas",
            [(12, 26)] = "St. Stephen's Day"
        };

    public static IReadOnlyList<string> GetHolidays(DateOnly date, string language = "hu")
    {
        var list = new List<string>(2);
        var fixedMap = language == "hu" ? FixedHu : FixedEn;
        if (fixedMap.TryGetValue((date.Month, date.Day), out var fixedName))
            list.Add(fixedName);

        var movable = GetMovableHolidays(date.Year, language);
        if (movable.TryGetValue(date, out var feast)
            && !list.Contains(feast, StringComparer.OrdinalIgnoreCase))
            list.Insert(0, feast);

        return list;
    }

    public static IReadOnlyDictionary<DateOnly, string> GetMovableHolidays(int year, string language)
    {
        var easter = MovableFeastCalculator.EasterSunday(year);
        var hu = language == "hu";
        return new Dictionary<DateOnly, string>
        {
            [easter.AddDays(-46)] = hu ? "Hamvazószerda" : "Ash Wednesday",
            [easter.AddDays(-2)] = hu ? "Nagypéntek" : "Good Friday",
            [easter] = hu ? "Húsvét" : "Easter",
            [easter.AddDays(1)] = hu ? "Húsvéthétfő" : "Easter Monday",
            [easter.AddDays(39)] = hu ? "Mennybemenetel" : "Ascension",
            [easter.AddDays(49)] = hu ? "Pünkösd" : "Pentecost",
            [easter.AddDays(50)] = hu ? "Pünkösdhétfő" : "Whit Monday",
            [easter.AddDays(60)] = hu ? "Úrnapja" : "Corpus Christi"
        };
    }
}
