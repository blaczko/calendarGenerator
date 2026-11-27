using System.Text.Json;
using System.Text.Json.Serialization;
using CalendarGenerator.Core.Models;

namespace CalendarGenerator.Core.Storage;

public sealed class ProjectStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() }
    };

    public string ProjectsRoot { get; }

    public ProjectStore(string? root = null)
    {
        ProjectsRoot = root ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            "CatholicCalendarCreator",
            "Projects");
        Directory.CreateDirectory(ProjectsRoot);
    }

    public string GetProjectFolder(CalendarProject project)
    {
        var folder = Path.Combine(ProjectsRoot, project.Id.ToString("N"));
        Directory.CreateDirectory(folder);
        Directory.CreateDirectory(Path.Combine(folder, "photos"));
        Directory.CreateDirectory(Path.Combine(folder, "templates"));
        return folder;
    }

    public string? GetProjectJsonPath(Guid projectId)
    {
        var path = Path.Combine(ProjectsRoot, projectId.ToString("N"), "project.json");
        return File.Exists(path) ? path : null;
    }

    public async Task<CalendarProject?> LoadByIdAsync(string? projectId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(projectId) || !Guid.TryParse(projectId, out var id))
            return null;
        var path = GetProjectJsonPath(id);
        return path is null ? null : await LoadAsync(path, ct);
    }

    public async Task<string> SaveAsync(CalendarProject project, CancellationToken ct = default)
    {
        project.Paper.ApplyPreset();
        project.ModifiedAt = DateTimeOffset.Now;

        var folder = GetProjectFolder(project);
        await CopyPhotosAsync(project, folder, ct);
        await CopyTemplateImagesAsync(project, folder, ct);
        await CopyThemeImagesAsync(project, folder, ct);

        var path = Path.Combine(folder, "project.json");
        project.FilePath = path;

        await using var stream = File.Create(path);
        await JsonSerializer.SerializeAsync(stream, project, JsonOptions, ct);
        return path;
    }

    public async Task<CalendarProject?> LoadAsync(string path, CancellationToken ct = default)
    {
        if (!File.Exists(path))
            return null;

        await using var stream = File.OpenRead(path);
        var project = await JsonSerializer.DeserializeAsync<CalendarProject>(stream, JsonOptions, ct);
        if (project is not null)
            project.FilePath = path;
        return project;
    }

    public async Task<CalendarProject?> FindByOrderIdAsync(string? orderId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(orderId))
            return null;

        CalendarProject? best = null;
        var bestScore = int.MinValue;
        var bestModified = DateTimeOffset.MinValue;

        foreach (var path in ListProjectFiles())
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var project = await LoadAsync(path, ct);
                if (project is null || !MatchesOrder(project, orderId))
                    continue;

                if (string.IsNullOrWhiteSpace(project.LinkedOrderId))
                    project.LinkedOrderId = orderId;

                var score = ScoreProjectEdits(project);
                if (score > bestScore
                    || (score == bestScore && project.ModifiedAt > bestModified))
                {
                    best = project;
                    bestScore = score;
                    bestModified = project.ModifiedAt;
                }
            }
            catch
            {
                // skip corrupt
            }
        }

        return best;
    }

    /// <summary>
    /// Picks the most edited project among candidates (avoids a fresh reopen overwriting crops/templates).
    /// </summary>
    public static CalendarProject? PickRichest(params CalendarProject?[] candidates)
    {
        CalendarProject? best = null;
        var bestScore = int.MinValue;
        var bestModified = DateTimeOffset.MinValue;
        foreach (var project in candidates)
        {
            if (project is null) continue;
            var score = ScoreProjectEdits(project);
            if (score > bestScore
                || (score == bestScore && project.ModifiedAt > bestModified))
            {
                best = project;
                bestScore = score;
                bestModified = project.ModifiedAt;
            }
        }

        return best;
    }

    public static bool MatchesOrder(CalendarProject project, string orderId)
    {
        if (string.Equals(project.LinkedOrderId, orderId, StringComparison.OrdinalIgnoreCase))
            return true;

        // Legacy projects named "{orderId}_..." before LinkedOrderId existed.
        if (project.Name.StartsWith(orderId + "_", StringComparison.OrdinalIgnoreCase))
            return true;

        if (string.Equals(project.Name, orderId, StringComparison.OrdinalIgnoreCase))
            return true;

        return false;
    }

    public static int ScoreProjectEdits(CalendarProject project)
    {
        var score = 0;
        score += project.CustomTemplates.Count * 40;
        score += project.Events.Count * 2;

        foreach (var month in project.Months)
        {
            if (!string.Equals(month.TemplateId, "soft-beige", StringComparison.OrdinalIgnoreCase))
                score += 25;

            if (month.Theme is not null
                && (!string.IsNullOrWhiteSpace(month.Theme.BackgroundImagePath)
                    || !string.IsNullOrWhiteSpace(month.Theme.ProjectCopyPath)))
                score += 20;

            foreach (var photo in month.Photos)
            {
                score += 3;
                if (photo.HasManualLayout)
                    score += 15;
                if (Math.Abs(photo.Zoom - 1.0) > 0.001)
                    score += 8;
                if (photo.CropX > 0.001 || photo.CropY > 0.001
                    || photo.CropWidth < 0.999 || photo.CropHeight < 0.999)
                    score += 20;
            }
        }

        return score;
    }

    public IReadOnlyList<string> ListProjectFiles()
    {
        if (!Directory.Exists(ProjectsRoot))
            return Array.Empty<string>();

        return Directory.GetDirectories(ProjectsRoot)
            .Select(d => Path.Combine(d, "project.json"))
            .Where(File.Exists)
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .ToList();
    }

    private static async Task CopyPhotosAsync(CalendarProject project, string folder, CancellationToken ct)
    {
        var photosDir = Path.Combine(folder, "photos");
        foreach (var month in project.Months)
        {
            foreach (var photo in month.Photos)
            {
                var source = ResolveExistingPath(photo.SourcePath, photo.ProjectCopyPath);
                if (source is null)
                    continue;

                var dest = Path.Combine(
                    photosDir,
                    $"{photo.Id:N}{Path.GetExtension(source)}");

                if (string.Equals(source, dest, StringComparison.OrdinalIgnoreCase))
                {
                    photo.ProjectCopyPath = dest;
                    continue;
                }

                // Avoid rewriting files that the UI may still have open (WPF image lock).
                if (File.Exists(dest)
                    && string.Equals(photo.ProjectCopyPath, dest, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                await Task.Run(() => CopyFileShared(source, dest), ct);
                photo.ProjectCopyPath = dest;
            }
        }
    }

    private static async Task CopyTemplateImagesAsync(CalendarProject project, string folder, CancellationToken ct)
    {
        var templatesDir = Path.Combine(folder, "templates");
        Directory.CreateDirectory(templatesDir);
        foreach (var template in project.CustomTemplates)
        {
            var source = ResolveExistingPath(template.BackgroundImagePath, template.ProjectCopyPath);
            if (source is null)
                continue;

            var dest = Path.Combine(templatesDir, $"{template.Id}{Path.GetExtension(source)}");
            if (string.Equals(source, dest, StringComparison.OrdinalIgnoreCase) || File.Exists(dest))
            {
                template.ProjectCopyPath = dest;
                template.BackgroundImagePath = dest;
                continue;
            }

            await Task.Run(() => CopyFileShared(source, dest), ct);
            template.ProjectCopyPath = dest;
            template.BackgroundImagePath = dest;
        }
    }

    private static async Task CopyThemeImagesAsync(CalendarProject project, string folder, CancellationToken ct)
    {
        var templatesDir = Path.Combine(folder, "templates");
        Directory.CreateDirectory(templatesDir);
        foreach (var month in project.Months)
        {
            var theme = month.Theme;
            if (theme is null) continue;

            var source = ResolveExistingPath(theme.BackgroundImagePath, theme.ProjectCopyPath);
            if (source is null)
                continue;

            var dest = Path.Combine(templatesDir, $"month-{month.Month:00}{Path.GetExtension(source)}");
            if (string.Equals(source, dest, StringComparison.OrdinalIgnoreCase) || File.Exists(dest))
            {
                theme.ProjectCopyPath = dest;
                theme.BackgroundImagePath = dest;
                continue;
            }

            await Task.Run(() => CopyFileShared(source, dest), ct);
            theme.ProjectCopyPath = dest;
            theme.BackgroundImagePath = dest;
        }
    }

    private static string? ResolveExistingPath(string? primary, string? fallback)
    {
        if (!string.IsNullOrWhiteSpace(primary) && File.Exists(primary))
            return primary;
        if (!string.IsNullOrWhiteSpace(fallback) && File.Exists(fallback))
            return fallback;
        return null;
    }

    private static void CopyFileShared(string source, string dest)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
        const int attempts = 5;
        for (var i = 0; i < attempts; i++)
        {
            try
            {
                using var input = new FileStream(
                    source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var output = new FileStream(
                    dest, FileMode.Create, FileAccess.Write, FileShare.Read);
                input.CopyTo(output);
                return;
            }
            catch (IOException) when (i < attempts - 1)
            {
                Thread.Sleep(120 * (i + 1));
            }
        }
    }
}
