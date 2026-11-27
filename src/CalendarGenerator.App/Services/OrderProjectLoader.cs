using System.IO;
using System.Security.Cryptography;
using CalendarGenerator.Core.Models;
using CalendarGenerator.Core.Orders;

namespace CalendarGenerator.App.Services;

public sealed class OrderProjectLoader
{
    private static readonly string[] MonthFolderPrefixes =
    [
        "01_", "02_", "03_", "04_", "05_", "06_",
        "07_", "08_", "09_", "10_", "11_", "12_"
    ];

    public void ApplyOrderToProject(CalendarProject project, OrderRecord order)
    {
        project.LinkedOrderId = order.OrderId;
        project.Name = string.IsNullOrWhiteSpace(order.FullName)
            ? order.OrderId
            : $"{order.OrderId}_{order.FullName}";
        project.Year = order.CalendarYear > 2000 ? order.CalendarYear : project.Year;
        project.Paper.Kind = order.PaperSize?.Trim().ToUpperInvariant() switch
        {
            "A3" => PaperSizeKind.A3,
            "A5" => PaperSizeKind.A5,
            _ => PaperSizeKind.A4
        };
        project.Paper.Orientation = string.Equals(order.CalendarFormatPref, "landscape", StringComparison.OrdinalIgnoreCase)
            ? PageOrientation.Landscape
            : PageOrientation.Portrait;
        project.Paper.ApplyPreset();

        project.Events.Clear();
        foreach (var ev in order.Events)
        {
            if (string.IsNullOrWhiteSpace(ev.Description)) continue;
            if (!TryParseEventDate(ev.EventDate, out var month, out var day)) continue;
            project.Events.Add(new CustomEvent
            {
                Month = month,
                Day = day,
                Description = ev.Description.Trim()
            });
        }

        if (string.IsNullOrWhiteSpace(order.LocalFolderPath) || !Directory.Exists(order.LocalFolderPath))
            return;

        for (var month = 1; month <= 12; month++)
        {
            var monthModel = project.GetMonth(month);
            monthModel.Photos.Clear();
            var folder = FindMonthFolder(order.LocalFolderPath, month);
            if (folder is null) continue;

            var maxPhotos = project.Paper.Kind == PaperSizeKind.A5 ? 2 : 12;
            var files = Directory.GetFiles(folder)
                .Where(IsImage)
                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                .ToList();

            foreach (var file in files.Take(maxPhotos))
            {
                monthModel.Photos.Add(CreatePhotoFromFile(file));
            }
        }
    }

    /// <summary>
    /// Updates year/paper/events from the order without wiping saved photo crops/layouts/themes.
    /// Adds only truly new folder photos; dedupes accidental duplicates from earlier syncs.
    /// </summary>
    public void RefreshOrderMetadataKeepingEdits(CalendarProject project, OrderRecord order)
    {
        project.LinkedOrderId = order.OrderId;
        project.Name = string.IsNullOrWhiteSpace(order.FullName)
            ? order.OrderId
            : $"{order.OrderId}_{order.FullName}";
        project.Year = order.CalendarYear > 2000 ? order.CalendarYear : project.Year;
        project.Paper.Kind = order.PaperSize?.Trim().ToUpperInvariant() switch
        {
            "A3" => PaperSizeKind.A3,
            "A5" => PaperSizeKind.A5,
            _ => PaperSizeKind.A4
        };
        project.Paper.Orientation = string.Equals(order.CalendarFormatPref, "landscape", StringComparison.OrdinalIgnoreCase)
            ? PageOrientation.Landscape
            : PageOrientation.Portrait;
        project.Paper.ApplyPreset();

        project.Events.Clear();
        foreach (var ev in order.Events)
        {
            if (string.IsNullOrWhiteSpace(ev.Description)) continue;
            if (!TryParseEventDate(ev.EventDate, out var month, out var day)) continue;
            project.Events.Add(new CustomEvent
            {
                Month = month,
                Day = day,
                Description = ev.Description.Trim()
            });
        }

        if (string.IsNullOrWhiteSpace(order.LocalFolderPath) || !Directory.Exists(order.LocalFolderPath))
        {
            DeduplicateAllMonths(project);
            return;
        }

        var maxPhotos = project.Paper.Kind == PaperSizeKind.A5 ? 2 : 12;
        for (var month = 1; month <= 12; month++)
        {
            var monthModel = project.GetMonth(month);
            DeduplicateMonthPhotos(monthModel);

            var folder = FindMonthFolder(order.LocalFolderPath, month);
            if (folder is null) continue;

            // Relink SourcePath to the current order folder when the same original file is there.
            RelinkSourcePaths(monthModel, folder);

            var known = BuildKnownPhotoKeys(monthModel);
            var knownHashes = BuildKnownContentHashes(monthModel);

            var files = Directory.GetFiles(folder)
                .Where(IsImage)
                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                .ToList();

            foreach (var file in files)
            {
                if (monthModel.Photos.Count >= maxPhotos)
                    break;

                var name = Path.GetFileName(file);
                var stem = StripUploadPrefix(name);
                if (known.Contains(name) || known.Contains(stem))
                    continue;

                // Full path already in project.
                if (monthModel.Photos.Any(p =>
                        string.Equals(p.SourcePath, file, StringComparison.OrdinalIgnoreCase)))
                    continue;

                var hash = TryComputeMd5(file);
                if (hash is not null && knownHashes.Contains(hash))
                    continue;

                var photo = CreatePhotoFromFile(file);
                monthModel.Photos.Add(photo);
                known.Add(name);
                if (hash is not null)
                    knownHashes.Add(hash);
            }
        }
    }

    private static PhotoItem CreatePhotoFromFile(string file) =>
        new()
        {
            Id = Guid.NewGuid(),
            SourcePath = file,
            OriginalFileName = StripUploadPrefix(Path.GetFileName(file)),
            AspectRatio = TryReadAspectRatio(file)
        };

    /// <summary>Apps Script stores files as "{guid}_{originalName}".</summary>
    internal static string StripUploadPrefix(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
            return string.Empty;

        var name = Path.GetFileName(fileName);
        var underscore = name.IndexOf('_');
        if (underscore > 0 && Guid.TryParse(name[..underscore], out _))
            return name[(underscore + 1)..];
        return name;
    }

    private static HashSet<string> BuildKnownPhotoKeys(MonthPhotos month)
    {
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var photo in month.Photos)
        {
            if (!string.IsNullOrWhiteSpace(photo.OriginalFileName))
            {
                known.Add(Path.GetFileName(photo.OriginalFileName));
                known.Add(StripUploadPrefix(photo.OriginalFileName));
            }

            if (!string.IsNullOrWhiteSpace(photo.SourcePath))
            {
                var sourceName = Path.GetFileName(photo.SourcePath);
                known.Add(StripUploadPrefix(sourceName));
                if (!LooksLikeGuidFileName(sourceName))
                    known.Add(sourceName);
            }

            // Do NOT use ProjectCopyPath GUID names — those caused false "missing" matches.
        }

        return known;
    }

    private static HashSet<string> BuildKnownContentHashes(MonthPhotos month)
    {
        var hashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var photo in month.Photos)
        {
            var path = ResolveReadablePath(photo);
            var hash = TryComputeMd5(path);
            if (hash is not null)
                hashes.Add(hash);
        }

        return hashes;
    }

    private static void RelinkSourcePaths(MonthPhotos month, string folder)
    {
        foreach (var photo in month.Photos)
        {
            var original = !string.IsNullOrWhiteSpace(photo.OriginalFileName)
                ? Path.GetFileName(photo.OriginalFileName)
                : (!LooksLikeGuidFileName(Path.GetFileName(photo.SourcePath ?? string.Empty))
                    ? Path.GetFileName(photo.SourcePath)
                    : null);
            if (string.IsNullOrWhiteSpace(original))
                continue;

            var candidate = Path.Combine(folder, original);
            if (!File.Exists(candidate))
                continue;

            photo.OriginalFileName = original;
            // Keep project copy for edits, but point SourcePath at the synced order file when present.
            if (!string.Equals(photo.SourcePath, candidate, StringComparison.OrdinalIgnoreCase))
                photo.SourcePath = candidate;
        }
    }

    private static void DeduplicateAllMonths(CalendarProject project)
    {
        foreach (var month in project.Months)
            DeduplicateMonthPhotos(month);
    }

    /// <summary>
    /// Removes duplicate photos introduced by earlier sync merges (same original name or same content).
    /// Keeps the first entry (preserves crops/layout on the kept copy).
    /// </summary>
    private static void DeduplicateMonthPhotos(MonthPhotos month)
    {
        if (month.Photos.Count <= 1)
            return;

        var keep = new List<PhotoItem>();
        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenHashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var photo in month.Photos)
        {
            var rawName = !string.IsNullOrWhiteSpace(photo.OriginalFileName)
                ? Path.GetFileName(photo.OriginalFileName)
                : Path.GetFileName(photo.SourcePath ?? string.Empty);
            var nameKey = string.IsNullOrWhiteSpace(rawName)
                ? null
                : StripUploadPrefix(rawName);

            if (string.IsNullOrWhiteSpace(nameKey) && LooksLikeGuidFileName(rawName))
                nameKey = null;

            var hash = TryComputeMd5(ResolveReadablePath(photo));
            var isDup =
                (nameKey is not null && !seenNames.Add(nameKey)) ||
                (hash is not null && !seenHashes.Add(hash));

            if (isDup)
                continue;

            if (!string.IsNullOrWhiteSpace(nameKey))
                photo.OriginalFileName = nameKey;

            keep.Add(photo);
        }

        if (keep.Count != month.Photos.Count)
        {
            month.Photos.Clear();
            month.Photos.AddRange(keep);
        }
    }

    private static string? ResolveReadablePath(PhotoItem photo)
    {
        if (!string.IsNullOrWhiteSpace(photo.ProjectCopyPath) && File.Exists(photo.ProjectCopyPath))
            return photo.ProjectCopyPath;
        if (!string.IsNullOrWhiteSpace(photo.SourcePath) && File.Exists(photo.SourcePath))
            return photo.SourcePath;
        return null;
    }

    private static string? TryComputeMd5(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return null;
        try
        {
            using var stream = File.OpenRead(path);
            var hash = MD5.HashData(stream);
            return Convert.ToHexString(hash);
        }
        catch
        {
            return null;
        }
    }

    private static bool LooksLikeGuidFileName(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
            return false;
        var stem = Path.GetFileNameWithoutExtension(fileName);
        return Guid.TryParse(stem, out _);
    }

    /// <summary>
    /// Accepts ISO yyyy-MM-dd (web form), culture-specific dates, or MM-dd fragments.
    /// </summary>
    internal static bool TryParseEventDate(string? raw, out int month, out int day)
    {
        month = 0;
        day = 0;
        if (string.IsNullOrWhiteSpace(raw))
            return false;

        var text = raw.Trim();
        if (DateTime.TryParseExact(
                text,
                ["yyyy-MM-dd", "yyyy.MM.dd", "yyyy/MM/dd", "dd.MM.yyyy", "dd/MM/yyyy"],
                System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None,
                out var exact))
        {
            month = exact.Month;
            day = exact.Day;
            return true;
        }

        if (DateTime.TryParse(
                text,
                System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AllowWhiteSpaces,
                out var inv))
        {
            month = inv.Month;
            day = inv.Day;
            return true;
        }

        if (DateTime.TryParse(text, out var local))
        {
            month = local.Month;
            day = local.Day;
            return true;
        }

        // month/day only (rare)
        var parts = text.Split(['-', '.', '/'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 2
            && int.TryParse(parts[0], out var m)
            && int.TryParse(parts[1], out var d)
            && m is >= 1 and <= 12
            && d is >= 1 and <= 31)
        {
            month = m;
            day = d;
            return true;
        }

        return false;
    }

    private static double TryReadAspectRatio(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            var decoder = System.Windows.Media.Imaging.BitmapDecoder.Create(
                stream,
                System.Windows.Media.Imaging.BitmapCreateOptions.DelayCreation,
                System.Windows.Media.Imaging.BitmapCacheOption.None);
            var frame = decoder.Frames[0];
            if (frame.PixelHeight <= 0) return 1.0;
            return (double)frame.PixelWidth / frame.PixelHeight;
        }
        catch
        {
            return 1.0;
        }
    }

    private static string? FindMonthFolder(string orderRoot, int month)
    {
        var prefix = MonthFolderPrefixes[month - 1];
        var photosRoot = Path.Combine(orderRoot, "photos");
        var searchRoots = Directory.Exists(photosRoot)
            ? new[] { orderRoot, photosRoot }
            : new[] { orderRoot };

        foreach (var root in searchRoots)
        {
            var match = Directory.GetDirectories(root)
                .FirstOrDefault(d => Path.GetFileName(d).StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
            if (match is not null) return match;
        }

        return null;
    }

    private static bool IsImage(string path)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        return ext is ".jpg" or ".jpeg" or ".png" or ".webp" or ".bmp";
    }
}
