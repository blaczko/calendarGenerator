using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;
using CalendarGenerator.App.Controls;
using CalendarGenerator.App.Services;
using CalendarGenerator.App.Windows;
using CalendarGenerator.Core.Calendar;
using CalendarGenerator.Core.Models;
using CalendarGenerator.Core.NameDays;
using CalendarGenerator.Core.Orders;
using CalendarGenerator.Core.Photos;
using CalendarGenerator.Core.Settings;
using CalendarGenerator.Core.Storage;
using CalendarGenerator.Core.Templates;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;

namespace CalendarGenerator.App.ViewModels;

public partial class MainViewModel : ObservableObject
{
    private readonly ProjectStore _store = new();
    private readonly TemplateLibrary _templates = new();
    private readonly NameDayRegistry _nameDays;
    private readonly CalendarEngine _calendarEngine;
    private readonly PageRenderService _pageRender = new();
    private readonly PdfExportService _pdfExport;
    private readonly AppSettingsStore _appSettingsStore = new();
    private readonly LocalOrderRepository _orderRepo = new();
    private readonly GoogleDriveOrderSyncService _driveSync = new();
    private readonly OrderProjectLoader _orderLoader = new();
    private AppSettings _appSettings;
    private CancellationTokenSource? _autoSaveCts;
    private readonly List<OrderRecord> _allOrders = [];

    public event EventHandler? PhotosChanged;

    public MainViewModel()
    {
        _nameDays = new NameDayRegistry([new HungarianCatholicNameDayProvider()]);
        _calendarEngine = new CalendarEngine(_nameDays.Get("hu-catholic"));
        _pdfExport = new PdfExportService(_pageRender, _calendarEngine);
        _appSettings = _appSettingsStore.Load();

        Project = new CalendarProject();
        Years = Enumerable.Range(DateTime.Now.Year - 1, 12).ToList();
        NameDaySources = _nameDays.All.ToList();
        Templates = new ObservableCollection<TemplateDefinition>();
        MonthOptions = Enumerable.Range(1, 12)
            .Select(m => new MonthOption(m, _calendarEngine.GetMonthName(m)))
            .ToList();

        ThemeEditor = new ThemeEditorViewModel(
            Project.GetMonth(1).GetOrCreateTheme(_templates, Project.CustomTemplates),
            OnThemeEdited);

        RefreshTemplates();
        RefreshEvents();
        RefreshPhotos();
        RefreshOrders();
        _ = RefreshPreviewAsync();
        // Do not autosave the empty startup project — that spawned duplicate "Új naptár" folders.
    }

    public IReadOnlyList<int> Years { get; }
    public IReadOnlyList<INameDayProvider> NameDaySources { get; }
    public IReadOnlyList<MonthOption> MonthOptions { get; }
    public ObservableCollection<TemplateDefinition> Templates { get; }
    public ObservableCollection<EventItemViewModel> Events { get; } = new();
    public ObservableCollection<PhotoThumbViewModel> CurrentMonthPhotos { get; } = new();
    public ThemeEditorViewModel ThemeEditor { get; }

    public IReadOnlyList<FormatOption> CalendarFormats { get; } =
        CalendarFormatInfo.All.Select(x => new FormatOption(x.Format, x.Name, x.Description)).ToList();

    public IReadOnlyList<CalendarAlignOption> CalendarAlignments { get; } =
    [
        new(CalendarPanelAlignment.Stretch, "Teljes szélesség"),
        new(CalendarPanelAlignment.Left, "Balra"),
        new(CalendarPanelAlignment.Center, "Középre"),
        new(CalendarPanelAlignment.Right, "Jobbra")
    ];

    public FormatOption? SelectedCalendarFormat
    {
        get => CalendarFormats.FirstOrDefault(f => f.Format == ThemeEditor.CalendarFormat);
        set
        {
            if (value is null) return;
            if (ThemeEditor.CalendarFormat == value.Format) return;
            ThemeEditor.ApplyCalendarFormat(value.Format);
            OnPropertyChanged();
            StatusMessage = $"Naptár stílus: {value.Name}";
        }
    }

    public IReadOnlyList<string> FontChoices { get; } = TemplateLibrary.FontChoices;

    public IReadOnlyList<ColorOption> ColorChoices { get; } =
    [
        new("#2C2C2C", "Sötét szürke"),
        new("#222222", "Fekete"),
        new("#5A554C", "Meleg szürke"),
        new("#3D2B1F", "Barna"),
        new("#1A3A5C", "Sötétkék"),
        new("#2E5A3C", "Zöld"),
        new("#C62828", "Piros"),
        new("#8B3A2A", "Terrakotta"),
        new("#555555", "Közép szürke"),
        new("#6B5B4F", "Taupe")
    ];

    [ObservableProperty] private CalendarProject _project = null!;
    [ObservableProperty] private NavPage _currentPage = NavPage.Admin;
    [ObservableProperty] private int _selectedMonth = 1;
    [ObservableProperty] private string _statusMessage = "Készen áll.";
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private double _exportProgress;
    [ObservableProperty] private BitmapSource? _previewImage;
    [ObservableProperty] private string _newEventDescription = string.Empty;
    [ObservableProperty] private int _newEventMonth = DateTime.Today.Month;
    [ObservableProperty] private int _newEventDay = DateTime.Today.Day;
    [ObservableProperty] private EventItemViewModel? _selectedEvent;
    [ObservableProperty] private PhotoThumbViewModel? _selectedPhoto;
    [ObservableProperty] private string _selectedTemplateId = "soft-beige";
    [ObservableProperty] private PageOrientation _selectedOrientation = PageOrientation.Portrait;
    [ObservableProperty] private PaperSizeKind _selectedPaperKind = PaperSizeKind.A4;
    [ObservableProperty] private string _newTemplateName = string.Empty;
    [ObservableProperty] private string _newTemplateImagePath = string.Empty;
    [ObservableProperty] private string _orderSearch = string.Empty;
    [ObservableProperty] private OrderRecord? _selectedOrder;
    [ObservableProperty] private string _activeOrderId = "—";
    [ObservableProperty] private bool _showHiddenOrders;
    private bool _suppressTemplateApply;

    public ObservableCollection<OrderRecord> FilteredOrders { get; } = new();
    public IReadOnlyList<string> OrderStatuses { get; } =
        ["LEAD", "NEW", "IN_PROGRESS", "CLIENT_REVIEW", "WAITING_FOR_CUSTOMER", "COMPLETED", "CANCELLED", "DEAD"];

    public bool CanDeleteSelectedTemplate =>
        Templates.FirstOrDefault(t => t.Id == SelectedTemplateId)?.IsCustom == true;

    public bool IsAdmin => CurrentPage == NavPage.Admin;
    public bool IsPhotos => CurrentPage == NavPage.Photos;
    public bool IsEvents => CurrentPage == NavPage.Events;
    public bool IsTemplates => CurrentPage == NavPage.Templates;
    public bool IsPreview => CurrentPage == NavPage.Preview;
    public bool IsExport => CurrentPage == NavPage.Export;

    partial void OnCurrentPageChanged(NavPage value)
    {
        OnPropertyChanged(nameof(IsAdmin));
        OnPropertyChanged(nameof(IsPhotos));
        OnPropertyChanged(nameof(IsEvents));
        OnPropertyChanged(nameof(IsTemplates));
        OnPropertyChanged(nameof(IsPreview));
        OnPropertyChanged(nameof(IsExport));

        if (value is NavPage.Preview or NavPage.Export or NavPage.Templates or NavPage.Photos)
            _ = RefreshPreviewAsync();
    }

    partial void OnOrderSearchChanged(string value) => ApplyOrderFilter();

    partial void OnShowHiddenOrdersChanged(bool value) => ApplyOrderFilter();

    partial void OnSelectedMonthChanged(int value)
    {
        RefreshPhotos();
        SyncThemeEditor();
        _ = RefreshPreviewAsync();
        ScheduleAutoSave();
    }

    partial void OnSelectedOrientationChanged(PageOrientation value)
    {
        Project.Paper.Orientation = value;
        Project.Paper.ApplyPreset();
        _ = RefreshPreviewAsync();
        ScheduleAutoSave();
    }

    partial void OnSelectedPaperKindChanged(PaperSizeKind value)
    {
        Project.Paper.Kind = value;
        Project.Paper.ApplyPreset();
        OnPropertyChanged(nameof(MaxPhotosPerMonth));
        _ = RefreshPreviewAsync();
        ScheduleAutoSave();
    }

    partial void OnSelectedTemplateIdChanged(string value)
    {
        if (_suppressTemplateApply || string.IsNullOrWhiteSpace(value)) return;

        var preset = _templates.Resolve(value, Project.CustomTemplates);
        var theme = PageTheme.FromTemplate(preset);
        ApplyThemeToAllMonths(value, theme);
        ThemeEditor.ReplaceTheme(Project.GetMonth(SelectedMonth).Theme!);
        OnPropertyChanged(nameof(CanDeleteSelectedTemplate));
        OnPropertyChanged(nameof(SelectedCalendarFormat));
        _ = RefreshPreviewAsync();
        ScheduleAutoSave();
        StatusMessage = $"Háttérsablon minden hónapra: {preset.DisplayName}";
    }

    private void SyncThemeEditor()
    {
        var month = Project.GetMonth(SelectedMonth);
        var theme = month.GetOrCreateTheme(_templates, Project.CustomTemplates);
        ThemeEditor.ReplaceTheme(theme);

        _suppressTemplateApply = true;
        SelectedTemplateId = month.TemplateId;
        _suppressTemplateApply = false;
        OnPropertyChanged(nameof(CanDeleteSelectedTemplate));
        OnPropertyChanged(nameof(SelectedCalendarFormat));
    }

    private int _previewGeneration;

    private void OnThemeEdited()
    {
        // ThemeEditor mutates the selected month's theme — mirror it to every page.
        ApplyThemeToAllMonths(SelectedTemplateId, ThemeEditor.Model);
        OnPropertyChanged(nameof(SelectedCalendarFormat));
        _ = RefreshPreviewAsync();
        ScheduleAutoSave();
    }

    private void ApplyThemeToAllMonths(string templateId, PageTheme source)
    {
        foreach (var month in Project.Months)
        {
            month.TemplateId = templateId;
            // Keep the edited instance on the selected month; clone for the rest.
            month.Theme = month.Month == SelectedMonth ? source : source.Clone();
        }
    }

    [RelayCommand]
    private void Navigate(string page)
    {
        if (Enum.TryParse<NavPage>(page, out var nav))
            CurrentPage = nav;
    }

    [RelayCommand]
    private void OpenAppSettings()
    {
        var window = new AppSettingsWindow
        {
            Owner = Application.Current.MainWindow
        };
        if (window.ShowDialog() == true)
        {
            _appSettings = window.Settings;
            RefreshOrders();
            StatusMessage = "Beállítások mentve.";
        }
        else
        {
            _appSettings = _appSettingsStore.Load();
        }
    }

    [RelayCommand]
    private void RefreshOrders()
    {
        _allOrders.Clear();
        _allOrders.AddRange(_orderRepo.LoadAll(_appSettings.OrdersSourceFolder));
        ApplyOrderFilter();
        StatusMessage = $"Megrendelések: {_allOrders.Count} (forrás: {_appSettings.OrdersSourceFolder})";
    }

    private void ApplyOrderFilter()
    {
        var q = (OrderSearch ?? string.Empty).Trim();
        var selectedId = SelectedOrder?.OrderId;
        FilteredOrders.Clear();
        IEnumerable<OrderRecord> src = _allOrders;

        if (!ShowHiddenOrders)
            src = src.Where(o => !IsHiddenStatus(o.Status));

        if (!string.IsNullOrWhiteSpace(q))
        {
            src = src.Where(o =>
                (o.OrderId?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false) ||
                (o.FullName?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false) ||
                (o.Phone?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false) ||
                (o.Email?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false) ||
                (o.Status?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false) ||
                (o.LocalNotes?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false));
        }

        foreach (var o in src
                     .OrderByDescending(LocalOrderRepository.LastModifiedKey)
                     .ThenByDescending(o => o.OrderId))
            FilteredOrders.Add(o);

        // Keep selection if still visible; otherwise clear when a DEAD order was hidden.
        if (!string.IsNullOrWhiteSpace(selectedId)
            && FilteredOrders.All(o =>
                !string.Equals(o.OrderId, selectedId, StringComparison.OrdinalIgnoreCase)))
        {
            SelectedOrder = null;
        }
    }

    private static bool IsHiddenStatus(string? status) =>
        string.Equals(status, "DEAD", StringComparison.OrdinalIgnoreCase);

    [RelayCommand]
    private async Task SyncOrdersFromDriveAsync()
    {
        IsBusy = true;
        try
        {
            _appSettings = _appSettingsStore.Load();
            if (!_appSettings.GoogleDriveConnected)
            {
                MessageBox.Show(
                    "Először csatlakozzon a Google Drive-hoz a ⚙ beállításokban.",
                    "Drive szinkron",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
                return;
            }

            var progress = new Progress<string>(msg => StatusMessage = msg);
            var count = await _driveSync.SyncOrdersAsync(_appSettings, progress);
            RefreshOrders();
            StatusMessage = $"Drive szinkron kész ({count} fájl).";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Drive hiba: {ex.Message}";
            MessageBox.Show(ex.Message, "Drive szinkron hiba", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            IsBusy = false;
        }
    }

    partial void OnSelectedOrderChanged(OrderRecord? value) =>
        OpenWhatsAppCommand.NotifyCanExecuteChanged();

    private bool CanOpenWhatsApp() => SelectedOrder is not null;

    [RelayCommand(CanExecute = nameof(CanOpenWhatsApp))]
    private void OpenWhatsApp()
    {
        if (SelectedOrder is null)
            return;

        var dialog = new WhatsAppMessageWindow(SelectedOrder, PersistWhatsAppFlags)
        {
            Owner = Application.Current.MainWindow
        };

        dialog.ShowDialog();
        OnPropertyChanged(nameof(SelectedOrder));
        if (dialog.DidPersist)
        {
            StatusMessage = SelectedOrder.WhatsAppWelcomeSent || SelectedOrder.WhatsAppReviewSent
                ? $"WhatsApp állapot mentve: {SelectedOrder.OrderId}"
                : $"WhatsApp frissítve: {SelectedOrder.OrderId}";
        }
    }

    private void PersistWhatsAppFlags(OrderRecord order)
    {
        if (string.IsNullOrWhiteSpace(order.LocalFolderPath))
            throw new InvalidOperationException("A megrendelés helyi mappája hiányzik — előbb szinkronizáljon Drive-ról.");
        SyncWhatsAppVerifiedPhone(order);
        _orderRepo.Save(order);
    }

    private static void SyncWhatsAppVerifiedPhone(OrderRecord order)
    {
        if (!order.WhatsAppVerified)
        {
            order.WhatsAppVerifiedPhone = string.Empty;
            return;
        }

        if (PhoneNumberHelper.TryNormalizeForWhatsApp(order.Phone, out var digits))
            order.WhatsAppVerifiedPhone = digits;
    }

    [RelayCommand]
    private async Task SaveSelectedOrderAsync()
    {
        if (SelectedOrder is null)
        {
            StatusMessage = "Nincs kijelölt megrendelés.";
            return;
        }

        try
        {
            // Keep order metadata in sync with the open project calendar events.
            if (!string.IsNullOrWhiteSpace(ActiveOrderId)
                && string.Equals(SelectedOrder.OrderId, ActiveOrderId, StringComparison.OrdinalIgnoreCase))
            {
                SyncProjectEventsToSelectedOrder(saveToDisk: false);
            }

            SyncWhatsAppVerifiedPhone(SelectedOrder);
            SelectedOrder.UpdatedAt = DateTime.UtcNow.ToString("O");
            _orderRepo.Save(SelectedOrder);

            // Push status to Google Sheet + Drive JSON so review page sees the same value.
            try
            {
                await GasApiClient.SetOrderStatusAsync(SelectedOrder.OrderId, SelectedOrder.Status);
                StatusMessage = $"Mentve + státusz szinkron: {SelectedOrder.OrderId} → {SelectedOrder.Status}";
            }
            catch (Exception syncEx)
            {
                StatusMessage =
                    $"Helyben mentve: {SelectedOrder.OrderId}. Státusz szinkron hiba: {syncEx.Message}";
            }

            ApplyOrderFilter();
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "Mentés hiba", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    [RelayCommand]
    private async Task OpenSelectedOrderAsync()
    {
        if (SelectedOrder is null)
        {
            StatusMessage = "Nincs kijelölt megrendelés.";
            return;
        }

        IsBusy = true;
        try
        {
            var restored = await TryLoadSavedProjectForOrderAsync(SelectedOrder);
            if (restored is not null)
            {
                Project = restored;
                Project.LinkedOrderId = SelectedOrder.OrderId;
                _orderLoader.RefreshOrderMetadataKeepingEdits(Project, SelectedOrder);
                StatusMessage = $"Megrendelés betöltve (mentett szerkesztéssel): {SelectedOrder.OrderId}";
            }
            else
            {
                Project = new CalendarProject();
                _orderLoader.ApplyOrderToProject(Project, SelectedOrder);
                StatusMessage = $"Megrendelés megnyitva: {SelectedOrder.OrderId}";
            }

            ActiveOrderId = SelectedOrder.OrderId;
            LinkOrderToProject(SelectedOrder, Project);
            SelectedPaperKind = Project.Paper.Kind;
            SelectedOrientation = Project.Paper.Orientation;
            SelectedMonth = 1;
            RefreshTemplates();
            SyncThemeEditor();
            RefreshEvents();
            RefreshPhotos();
            await RefreshPreviewAsync();
            // Persist link + project immediately so reopen always finds this Id.
            await PersistOpenProjectAsync();
            CurrentPage = NavPage.Photos;
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "Megnyitás hiba", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task<CalendarProject?> TryLoadSavedProjectForOrderAsync(OrderRecord order)
    {
        // 1) Explicit link on the order (strongest — survives duplicate project folders).
        CalendarProject? byLink = null;
        if (!string.IsNullOrWhiteSpace(order.LinkedProjectId))
            byLink = await _store.LoadByIdAsync(order.LinkedProjectId);

        CalendarProject? beside = null;
        // 2) Mirror beside the order folder.
        if (!string.IsNullOrWhiteSpace(order.LocalFolderPath))
        {
            var besideOrder = Path.Combine(order.LocalFolderPath, "00_Megrendelo_adatai", "project.json");
            if (File.Exists(besideOrder))
                beside = await _store.LoadAsync(besideOrder);
        }

        // 3) Documents projects matched by LinkedOrderId / name.
        var fromDocs = await _store.FindByOrderIdAsync(order.OrderId);

        // Prefer the explicitly linked project when it exists; otherwise the richest edits.
        CalendarProject? best;
        if (byLink is not null)
        {
            // If mirror/docs have clearly richer edits (legacy duplicates), prefer those
            // and retarget the order link on save.
            var richest = ProjectStore.PickRichest(byLink, beside, fromDocs);
            best = richest ?? byLink;
        }
        else
        {
            best = ProjectStore.PickRichest(beside, fromDocs);
        }

        if (best is not null)
            best.LinkedOrderId = order.OrderId;
        return best;
    }

    private void LinkOrderToProject(OrderRecord order, CalendarProject project)
    {
        project.LinkedOrderId = order.OrderId;
        var id = project.Id.ToString("N");
        if (string.Equals(order.LinkedProjectId, id, StringComparison.OrdinalIgnoreCase))
            return;

        order.LinkedProjectId = id;
        if (string.IsNullOrWhiteSpace(order.LocalFolderPath))
            return;

        try
        {
            _orderRepo.Save(order);
        }
        catch
        {
            // project save still keeps LinkedOrderId; link rewrite is best-effort
        }
    }

    [RelayCommand]
    private void ApplyYear()
    {
        _ = RefreshPreviewAsync();
        ScheduleAutoSave();
        StatusMessage = $"Naptár generálva: {Project.Year}";
    }

    public IReadOnlyList<int> NewEventDayOptions
    {
        get
        {
            var max = NewEventMonth == 2 ? 29 : DateTime.DaysInMonth(2001, Math.Clamp(NewEventMonth, 1, 12));
            return Enumerable.Range(1, max).ToList();
        }
    }

    partial void OnNewEventMonthChanged(int value)
    {
        OnPropertyChanged(nameof(NewEventDayOptions));
        var max = value == 2 ? 29 : DateTime.DaysInMonth(2001, Math.Clamp(value, 1, 12));
        if (NewEventDay > max)
            NewEventDay = max;
    }

    public const int MaxPhotosPerMonthDefault = 12;
    public const int MaxPhotosPerMonthA5 = 2;

    /// <summary>A5 desk calendars allow 2 photos/month; other sizes keep the desktop editing limit.</summary>
    public int MaxPhotosPerMonth =>
        SelectedPaperKind == PaperSizeKind.A5 || Project.Paper.Kind == PaperSizeKind.A5
            ? MaxPhotosPerMonthA5
            : MaxPhotosPerMonthDefault;

    [RelayCommand]
    private async Task AddPhotosAsync()
    {
        var dialog = new OpenFileDialog
        {
            Title = "Fényképek kiválasztása (több is kijelölhető)",
            Filter = "Képek|*.jpg;*.jpeg;*.png;*.webp;*.JPG;*.JPEG;*.PNG;*.WEBP|"
                   + "JPEG|*.jpg;*.jpeg;*.JPG;*.JPEG|"
                   + "PNG|*.png;*.PNG|"
                   + "WebP|*.webp;*.WEBP|"
                   + "Minden fájl|*.*",
            Multiselect = true,
            CheckFileExists = true,
            CheckPathExists = true
        };

        if (dialog.ShowDialog() != true)
            return;

        // FileNames contains every file chosen in one multi-select.
        await ImportPhotosAsync(dialog.FileNames);
    }

    public async Task ImportPhotosAsync(IEnumerable<string> paths)
    {
        var month = Project.GetMonth(SelectedMonth);
        var maxPhotos = MaxPhotosPerMonth;
        var remaining = maxPhotos - month.Photos.Count;
        if (remaining <= 0)
        {
            StatusMessage = $"Maximum {maxPhotos} fénykép / hónap.";
            return;
        }

        var selected = paths
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (selected.Count == 0)
        {
            StatusMessage = "Nem lett fénykép kiválasztva.";
            return;
        }

        IsBusy = true;
        var added = 0;
        var skipped = 0;
        try
        {
            var cache = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "CatholicCalendarCreator", "imports");

            foreach (var path in selected)
            {
                if (added >= remaining)
                {
                    skipped++;
                    continue;
                }

                if (!File.Exists(path) || !PhotoImportService.IsSupported(path))
                {
                    skipped++;
                    continue;
                }

                try
                {
                    var prepared = await PhotoImportService.PrepareAsync(path, cache);
                    month.Photos.Add(new PhotoItem
                    {
                        SourcePath = prepared.Path,
                        OriginalFileName = Path.GetFileName(path),
                        AspectRatio = prepared.AspectRatio
                    });
                    added++;
                }
                catch (Exception ex)
                {
                    skipped++;
                    StatusMessage = $"Kép betöltési hiba: {ex.Message}";
                }
            }

            RefreshPhotos();
            await RefreshPreviewAsync();
            ScheduleAutoSave();

            StatusMessage = skipped > 0
                ? $"{added} fénykép hozzáadva ({skipped} kihagyva). Összesen: {month.Photos.Count}/{maxPhotos}."
                : $"{added} fénykép hozzáadva. Összesen: {month.Photos.Count}/{maxPhotos}.";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void RemoveSelectedPhoto()
    {
        if (SelectedPhoto is null) return;
        var month = Project.GetMonth(SelectedMonth);
        month.Photos.Remove(SelectedPhoto.Photo);
        SelectedPhoto = null;
        RefreshPhotos();
        _ = RefreshPreviewAsync();
        ScheduleAutoSave();
    }

    [RelayCommand]
    private void ClearMonthPhotos()
    {
        Project.GetMonth(SelectedMonth).Photos.Clear();
        RefreshPhotos();
        _ = RefreshPreviewAsync();
        ScheduleAutoSave();
    }

    [RelayCommand]
    private void AddEvent()
    {
        if (string.IsNullOrWhiteSpace(NewEventDescription))
        {
            StatusMessage = "Adjon meg eseményleírást.";
            return;
        }

        var evt = new CustomEvent
        {
            Month = NewEventMonth,
            Day = NewEventDay,
            Description = NewEventDescription.Trim()
        };
        evt.ClampToValidDay();
        Project.Events.Add(evt);
        NewEventDescription = string.Empty;
        RefreshEvents();
        SyncProjectEventsToSelectedOrder();
        _ = RefreshPreviewAsync();
        ScheduleAutoSave();
        StatusMessage = "Esemény hozzáadva.";
    }

    [RelayCommand]
    private void DeleteSelectedEvent()
    {
        if (SelectedEvent is null) return;
        Project.Events.Remove(SelectedEvent.Model);
        SelectedEvent = null;
        RefreshEvents();
        SyncProjectEventsToSelectedOrder();
        _ = RefreshPreviewAsync();
        ScheduleAutoSave();
    }

    [RelayCommand]
    private void LoadSelectedEvent()
    {
        if (SelectedEvent is null) return;
        NewEventMonth = SelectedEvent.Month;
        NewEventDay = SelectedEvent.Day;
        NewEventDescription = SelectedEvent.Description;
    }

    [RelayCommand]
    private void UpdateSelectedEvent()
    {
        if (SelectedEvent is null)
        {
            StatusMessage = "Válasszon eseményt a módosításhoz.";
            return;
        }

        if (string.IsNullOrWhiteSpace(NewEventDescription))
        {
            StatusMessage = "Adjon meg eseményleírást.";
            return;
        }

        SelectedEvent.Month = NewEventMonth;
        SelectedEvent.Day = NewEventDay;
        SelectedEvent.Description = NewEventDescription.Trim();
        RefreshEvents();
        SyncProjectEventsToSelectedOrder();
        _ = RefreshPreviewAsync();
        ScheduleAutoSave();
        StatusMessage = "Esemény módosítva.";
    }

    [RelayCommand]
    private void ResetPhotoLayouts()
    {
        foreach (var month in Project.Months)
        {
            foreach (var photo in month.Photos)
                photo.HasManualLayout = false;
        }

        PhotosChanged?.Invoke(this, EventArgs.Empty);
        _ = RefreshPreviewAsync();
        ScheduleAutoSave();
        StatusMessage = "Automatikus fénykép-elrendezés minden hónapra visszaállítva.";
    }

    public void NotifyPhotoLayoutChanged()
    {
        // Interactive preview pages already show the new layout; skip full re-render.
        ScheduleAutoSave();
        StatusMessage = "Fénykép elrendezés frissítve.";
    }

    public void BindInteractivePreview(CalendarPageControl control, int monthNumber)
    {
        var size = _pageRender.GetPageSizeDip(Project.Paper);
        var month = _calendarEngine.BuildMonth(Project, monthNumber);
        var monthPhotos = Project.GetMonth(monthNumber);
        var theme = monthPhotos.GetOrCreateTheme(_templates, Project.CustomTemplates);
        var (photoW, photoH) = PageRenderService.GetPhotoAreaSize(size, theme);
        var collage = new CollageEngine().Build(monthPhotos.Photos, photoW / photoH);

        control.Width = size.Width;
        control.Height = size.Height;
        control.Bind(month, monthPhotos, collage, theme, size, interactivePhotos: true);
    }

    public void BindAllInteractivePreviews(IEnumerable<CalendarPageControl> pages)
    {
        foreach (var page in pages)
        {
            var month = page.Tag is int m ? m : 0;
            if (month is < 1 or > 12) continue;
            BindInteractivePreview(page, month);
        }
    }

    [RelayCommand]
    private void ApplyTemplateToAll()
    {
        var source = Project.GetMonth(SelectedMonth).GetOrCreateTheme(_templates, Project.CustomTemplates);
        ApplyThemeToAllMonths(SelectedTemplateId, source);
        StatusMessage = "Megjelenés alkalmazva minden hónapra.";
        ScheduleAutoSave();
        _ = RefreshPreviewAsync();
    }

    [RelayCommand]
    private async Task SetMonthBackgroundImageAsync()
    {
        var dialog = new OpenFileDialog
        {
            Title = "Háttérkép minden hónaphoz",
            Filter = "Képek|*.jpg;*.jpeg;*.png;*.webp;*.JPG;*.JPEG;*.PNG;*.WEBP",
            Multiselect = false
        };
        if (dialog.ShowDialog() != true)
            return;

        try
        {
            var cache = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "CatholicCalendarCreator", "templates");
            Directory.CreateDirectory(cache);
            var prepared = await PhotoImportService.PrepareAsync(dialog.FileName, cache);

            var theme = Project.GetMonth(SelectedMonth).GetOrCreateTheme(_templates, Project.CustomTemplates);
            theme.BackgroundImagePath = prepared.Path;
            theme.ProjectCopyPath = null;
            theme.BackgroundStyle = TemplateStyle.CustomImage;
            ApplyThemeToAllMonths(SelectedTemplateId, theme);
            ThemeEditor.ReplaceTheme(Project.GetMonth(SelectedMonth).Theme!);
            ThemeEditor.NotifyBackgroundChanged();
            StatusMessage = "Háttérkép beállítva minden hónapra.";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Háttérkép hiba: {ex.Message}";
        }
    }

    [RelayCommand]
    private void ClearMonthBackgroundImage()
    {
        var theme = Project.GetMonth(SelectedMonth).GetOrCreateTheme(_templates, Project.CustomTemplates);
        theme.BackgroundImagePath = null;
        theme.ProjectCopyPath = null;
        if (theme.BackgroundStyle == TemplateStyle.CustomImage)
            theme.BackgroundStyle = TemplateStyle.SoftOrganic;
        ApplyThemeToAllMonths(SelectedTemplateId, theme);
        ThemeEditor.ReplaceTheme(Project.GetMonth(SelectedMonth).Theme!);
        ThemeEditor.NotifyBackgroundChanged();
        StatusMessage = "Egyedi háttérkép eltávolítva minden hónapról.";
    }

    [RelayCommand]
    private void BrowseTemplateImage()
    {
        var dialog = new OpenFileDialog
        {
            Title = "Háttérkép kiválasztása",
            Filter = "Képek|*.jpg;*.jpeg;*.png;*.webp;*.JPG;*.JPEG;*.PNG;*.WEBP",
            Multiselect = false
        };
        if (dialog.ShowDialog() != true)
            return;

        NewTemplateImagePath = dialog.FileName;
        if (string.IsNullOrWhiteSpace(NewTemplateName))
            NewTemplateName = Path.GetFileNameWithoutExtension(dialog.FileName);
    }

    [RelayCommand]
    private async Task CreateCustomTemplateAsync()
    {
        if (string.IsNullOrWhiteSpace(NewTemplateImagePath) || !File.Exists(NewTemplateImagePath))
        {
            StatusMessage = "Válasszon háttérképet az új sablonhoz.";
            return;
        }

        if (string.IsNullOrWhiteSpace(NewTemplateName))
        {
            StatusMessage = "Adjon nevet az új sablonnak.";
            return;
        }

        try
        {
            var cache = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "CatholicCalendarCreator", "templates");
            Directory.CreateDirectory(cache);
            var prepared = await PhotoImportService.PrepareAsync(NewTemplateImagePath, cache);

            var template = new TemplateDefinition
            {
                Id = "custom-" + Guid.NewGuid().ToString("N")[..12],
                DisplayName = NewTemplateName.Trim(),
                Description = "Egyedi háttérkép",
                PrimaryHex = "#F5F0E8",
                SecondaryHex = "#E4D9C8",
                AccentHex = "#C4B09A",
                Style = TemplateStyle.CustomImage,
                BackgroundImagePath = prepared.Path,
                CalendarFormat = ThemeEditor.CalendarFormat,
                FontFamily = ThemeEditor.FontFamily,
                PhotoBorderThickness = ThemeEditor.PhotoBorderThickness,
                PhotoBorderColorHex = ThemeEditor.PhotoBorderColorHex,
                PhotoCornerRadius = ThemeEditor.PhotoCornerRadius
            };

            Project.CustomTemplates.Insert(0, template);
            RefreshTemplates();
            SelectedTemplateId = template.Id;
            NewTemplateName = string.Empty;
            NewTemplateImagePath = string.Empty;
            ScheduleAutoSave();
            StatusMessage = $"Új sablon létrehozva: {template.DisplayName}";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Sablon hiba: {ex.Message}";
        }
    }

    [RelayCommand]
    private void DeleteCustomTemplate()
    {
        var template = Templates.FirstOrDefault(t => t.Id == SelectedTemplateId);
        if (template is null || !template.IsCustom)
        {
            StatusMessage = "Csak egyedi sablon törölhető.";
            return;
        }

        Project.CustomTemplates.RemoveAll(t => t.Id == template.Id);
        foreach (var month in Project.Months.Where(m => m.TemplateId == template.Id))
        {
            month.TemplateId = "soft-beige";
            month.Theme = null;
        }

        RefreshTemplates();
        SyncThemeEditor();
        ScheduleAutoSave();
        StatusMessage = $"Sablon törölve: {template.DisplayName}";
    }

    private void RefreshTemplates()
    {
        Templates.Clear();
        foreach (var t in _templates.MergeWithCustom(Project.CustomTemplates))
            Templates.Add(t);
        OnPropertyChanged(nameof(CanDeleteSelectedTemplate));
    }

    [RelayCommand]
    private async Task RefreshPreviewAsync()
    {
        var generation = Interlocked.Increment(ref _previewGeneration);
        try
        {
            var monthIndex = SelectedMonth;
            var model = _calendarEngine.BuildMonth(Project, monthIndex);
            // Capture theme snapshot so render always uses the latest style.
            var monthPhotos = Project.GetMonth(monthIndex);
            _ = monthPhotos.GetOrCreateTheme(_templates, Project.CustomTemplates);

            var bitmap = await Application.Current.Dispatcher.InvokeAsync(() =>
                _pageRender.RenderMonth(Project, model, dpi: 120));

            if (generation != _previewGeneration)
                return;

            PreviewImage = bitmap;
        }
        catch (Exception ex)
        {
            if (generation == _previewGeneration)
                StatusMessage = $"Előnézet hiba: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task PrevMonthAsync()
    {
        SelectedMonth = SelectedMonth <= 1 ? 12 : SelectedMonth - 1;
        await Task.CompletedTask;
    }

    [RelayCommand]
    private async Task NextMonthAsync()
    {
        SelectedMonth = SelectedMonth >= 12 ? 1 : SelectedMonth + 1;
        await Task.CompletedTask;
    }

    [RelayCommand]
    private async Task SaveProjectAsync()
    {
        IsBusy = true;
        try
        {
            var path = await PersistOpenProjectAsync();
            StatusMessage = $"Projekt mentve: {path}";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Mentési hiba: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task<string> PersistOpenProjectAsync(CancellationToken ct = default)
    {
        if (!string.IsNullOrWhiteSpace(ActiveOrderId) && ActiveOrderId != "—")
            Project.LinkedOrderId = ActiveOrderId;

        var path = await _store.SaveAsync(Project, ct);

        // Mirror beside the order + keep order.LinkedProjectId pointing at this project.
        var order = ResolveOpenOrder();
        if (order is not null)
        {
            LinkOrderToProject(order, Project);

            if (!string.IsNullOrWhiteSpace(order.LocalFolderPath))
            {
                var metaDir = Path.Combine(order.LocalFolderPath, "00_Megrendelo_adatai");
                Directory.CreateDirectory(metaDir);
                var mirror = Path.Combine(metaDir, "project.json");
                File.Copy(path, mirror, overwrite: true);
            }
        }

        return path;
    }

    private OrderRecord? ResolveOpenOrder()
    {
        if (!string.IsNullOrWhiteSpace(ActiveOrderId) && ActiveOrderId != "—")
        {
            var match = _allOrders.FirstOrDefault(o =>
                string.Equals(o.OrderId, ActiveOrderId, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
                return match;
        }

        return SelectedOrder;
    }

    [RelayCommand]
    private async Task LoadProjectAsync()
    {
        var dialog = new OpenFileDialog
        {
            Title = "Projekt megnyitása",
            Filter = "Naptár projekt|project.json",
            InitialDirectory = _store.ProjectsRoot
        };
        if (dialog.ShowDialog() != true) return;

        IsBusy = true;
        try
        {
            var loaded = await _store.LoadAsync(dialog.FileName);
            if (loaded is null)
            {
                StatusMessage = "A projekt nem tölthető be.";
                return;
            }

            Project = loaded;
            SelectedPaperKind = Project.Paper.Kind;
            SelectedOrientation = Project.Paper.Orientation;
            SelectedMonth = 1;
            RefreshTemplates();
            SyncThemeEditor();
            // Older projects may have per-month themes — unify onto the first month's look.
            ApplyThemeToAllMonths(SelectedTemplateId, ThemeEditor.Model);
            RefreshEvents();
            RefreshPhotos();
            await RefreshPreviewAsync();
            StatusMessage = $"Betöltve: {Project.Name}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task NewProjectAsync()
    {
        Project = new CalendarProject();
        ActiveOrderId = "—";
        SelectedOrder = null;
        SelectedMonth = 1;
        SelectedPaperKind = PaperSizeKind.A4;
        SelectedOrientation = PageOrientation.Portrait;
        Project.Paper.Kind = PaperSizeKind.A4;
        Project.Paper.Orientation = PageOrientation.Portrait;
        Project.Paper.ApplyPreset();
        RefreshTemplates();
        SyncThemeEditor();
        RefreshEvents();
        RefreshPhotos();
        await RefreshPreviewAsync();
        StatusMessage = "Új projekt létrehozva.";
    }

    [RelayCommand]
    private async Task ExportPdfAsync()
    {
        _appSettings = _appSettingsStore.Load();
        if (string.IsNullOrWhiteSpace(_appSettings.PdfOutputFolder))
        {
            MessageBox.Show(
                "Állítsa be a PDF kimeneti mappát a ⚙ beállításokban.",
                "Export",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        Directory.CreateDirectory(_appSettings.PdfOutputFolder);
        var orderId = ActiveOrderId is null || ActiveOrderId == "—"
            ? $"Naptar_{Project.Year}"
            : ActiveOrderId;

        IsBusy = true;
        ExportProgress = 0;
        try
        {
            var progress = new Progress<string>(msg =>
            {
                StatusMessage = msg;
                if (msg.Contains('/'))
                {
                    var parts = msg.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    var fraction = parts.FirstOrDefault(p => p.Contains('/'));
                    if (fraction is not null)
                    {
                        var nums = fraction.TrimEnd('…', '.').Split('/');
                        if (nums.Length == 2 && int.TryParse(nums[0], out var a) && int.TryParse(nums[1], out var b) && b > 0)
                            ExportProgress = a * 50.0 / b;
                    }
                }
                else if (msg.Contains("vízjel", StringComparison.OrdinalIgnoreCase) ||
                         msg.Contains("előnézet", StringComparison.OrdinalIgnoreCase))
                {
                    ExportProgress = 70;
                }
                else if (msg.Contains("PDF (tiszta)", StringComparison.OrdinalIgnoreCase))
                {
                    ExportProgress = 55;
                }
                else if (msg.Contains("Kész"))
                {
                    ExportProgress = 100;
                }
            });

            // Persist crops/templates before export so reopen matches what was printed.
            await PersistOpenProjectAsync();

            var (clean, previewStrip) = await _pdfExport.ExportOrderPairAsync(
                Project,
                _appSettings.PdfOutputFolder,
                orderId,
                progress);

            var openOrder = ResolveOpenOrder();
            // Keep a copy next to the order metadata for local review / re-upload.
            if (openOrder is not null && !string.IsNullOrWhiteSpace(openOrder.LocalFolderPath))
            {
                var metaDir = Path.Combine(openOrder.LocalFolderPath, "00_Megrendelo_adatai");
                Directory.CreateDirectory(metaDir);
                File.Copy(previewStrip, Path.Combine(metaDir, "preview_strip.jpg"), overwrite: true);
            }

            var driveNote = string.Empty;
            var driveFolderId = ResolveDriveFolderId(openOrder);
            if (string.IsNullOrWhiteSpace(driveFolderId))
            {
                driveNote = "\n\nDrive feltöltés kihagyva: nincs Drive mappa azonosító a megrendelésen." +
                            "\nFuttasson Drive szinkront, majd exportáljon újra.";
            }
            else if (!_appSettings.GoogleDriveConnected || string.IsNullOrWhiteSpace(_appSettings.GoogleClientId))
            {
                driveNote = "\n\nDrive feltöltés kihagyva: a Drive nincs csatlakoztatva a beállításokban.";
            }
            else
            {
                try
                {
                    await _driveSync.UploadPreviewStripAsync(
                        _appSettings,
                        driveFolderId,
                        previewStrip,
                        progress);
                    driveNote = "\n\nElőnézet feltöltve a Drive-ra (web áttekintő oldal).";

                    // Lock customer web edits and show design preview only.
                    await MarkOrderClientReviewAsync(openOrder, orderId, progress);
                    driveNote += "\nStátusz: CLIENT_REVIEW (ügyfél áttekintés).";
                }
                catch (Exception uploadEx)
                {
                    driveNote = $"\n\nDrive feltöltés nem sikerült: {uploadEx.Message}\n" +
                                "Csatlakozzon újra a Drive-hoz a beállításokban (írási jogosultság kell), majd exportáljon újra.";
                }
            }

            StatusMessage = $"Export kész: {Path.GetFileName(clean)} + {Path.GetFileName(previewStrip)}";
            MessageBox.Show(
                $"Export elkészült:\n\n{clean}\n\n{previewStrip}{driveNote}",
                "Export",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            StatusMessage = $"PDF hiba: {ex.Message}";
            MessageBox.Show(ex.Message, "Export hiba", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task MarkOrderClientReviewAsync(
        OrderRecord? order,
        string orderId,
        IProgress<string>? progress)
    {
        ApplyLocalStatus(orderId, "CLIENT_REVIEW", order);
        progress?.Report("Státusz: CLIENT_REVIEW…");
        try
        {
            await GasApiClient.SetOrderStatusAsync(orderId, "CLIENT_REVIEW");
            ApplyLocalStatus(orderId, "CLIENT_REVIEW", order);
            ApplyOrderFilter();
            OnPropertyChanged(nameof(SelectedOrder));
        }
        catch (Exception ex)
        {
            // Preview is already up; sheet status can be set manually if GAS deploy lags.
            progress?.Report("Státusz frissítés figyelmeztetés: " + ex.Message);
        }
    }

    private void ApplyLocalStatus(string orderId, string status, OrderRecord? preferred = null)
    {
        void set(OrderRecord o)
        {
            o.Status = status;
            if (!string.IsNullOrWhiteSpace(o.LocalFolderPath))
            {
                try { _orderRepo.Save(o); }
                catch { /* best-effort */ }
            }
        }

        if (preferred is not null)
            set(preferred);

        foreach (var o in _allOrders)
        {
            if (string.Equals(o.OrderId, orderId, StringComparison.OrdinalIgnoreCase))
                set(o);
        }

        if (SelectedOrder is not null
            && string.Equals(SelectedOrder.OrderId, orderId, StringComparison.OrdinalIgnoreCase))
            SelectedOrder.Status = status;
    }

    private static string ResolveDriveFolderId(OrderRecord? order)
    {
        if (order is null) return string.Empty;
        if (!string.IsNullOrWhiteSpace(order.DriveFolderId))
            return order.DriveFolderId.Trim();

        var url = order.DriveFolderUrl ?? string.Empty;
        var marker = "/folders/";
        var idx = url.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (idx < 0) return string.Empty;
        var id = url[(idx + marker.Length)..];
        var cut = id.IndexOfAny(['?', '/', '&']);
        if (cut >= 0) id = id[..cut];
        return id.Trim();
    }

    private void RefreshEvents()
    {
        Events.Clear();
        foreach (var e in Project.Events.OrderBy(x => x.Month).ThenBy(x => x.Day).ThenBy(x => x.Description))
            Events.Add(new EventItemViewModel(e));
    }

    /// <summary>
    /// Writes the open project's events back into the selected order JSON so a later
    /// Drive re-open / reopen from Megrendelések keeps the same annotations.
    /// </summary>
    private void SyncProjectEventsToSelectedOrder(bool saveToDisk = true)
    {
        if (SelectedOrder is null || string.IsNullOrWhiteSpace(ActiveOrderId))
            return;
        if (!string.Equals(SelectedOrder.OrderId, ActiveOrderId, StringComparison.OrdinalIgnoreCase))
            return;

        SelectedOrder.Events = Project.Events
            .Where(e => !string.IsNullOrWhiteSpace(e.Description))
            .Select(e =>
            {
                e.ClampToValidDay();
                return new OrderEvent
                {
                    EventDate = $"{Project.Year:D4}-{e.Month:D2}-{e.Day:D2}",
                    Description = e.Description.Trim()
                };
            })
            .ToList();

        SelectedOrder.PaperSize = Project.Paper.SizeLabel;
        SelectedOrder.CalendarFormatPref = Project.Paper.OrientationLabel;
        if (string.IsNullOrWhiteSpace(SelectedOrder.PrintFinish))
            SelectedOrder.PrintFinish = "fenyes";

        if (!saveToDisk || string.IsNullOrWhiteSpace(SelectedOrder.LocalFolderPath))
            return;

        try
        {
            _orderRepo.Save(SelectedOrder);
        }
        catch
        {
            // best-effort; project autosave still keeps a local copy
        }
    }

    private void RefreshPhotos()
    {
        CurrentMonthPhotos.Clear();
        foreach (var p in Project.GetMonth(SelectedMonth).Photos)
            CurrentMonthPhotos.Add(new PhotoThumbViewModel(p));
        PhotosChanged?.Invoke(this, EventArgs.Empty);
    }

    private void ScheduleAutoSave()
    {
        _autoSaveCts?.Cancel();
        _autoSaveCts = new CancellationTokenSource();
        var token = _autoSaveCts.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(1500, token);
                await PersistOpenProjectAsync(token);
                await Application.Current.Dispatcher.InvokeAsync(() =>
                {
                    if (!IsBusy)
                        StatusMessage = "Automatikus mentés kész.";
                });
            }
            catch (OperationCanceledException) { }
            catch
            {
                // ignore background auto-save errors
            }
        }, token);
    }

    /// <summary>Flush pending edits immediately (app close / restart).</summary>
    public async Task FlushPendingSaveAsync()
    {
        _autoSaveCts?.Cancel();
        try
        {
            // Skip empty untitled startup project.
            if (string.IsNullOrWhiteSpace(ActiveOrderId) || ActiveOrderId == "—")
            {
                if (Project.Months.All(m => m.Photos.Count == 0) && Project.CustomTemplates.Count == 0)
                    return;
            }

            await PersistOpenProjectAsync();
        }
        catch
        {
            // best-effort on shutdown
        }
    }

}

public sealed record CalendarAlignOption(CalendarPanelAlignment Value, string Name)
{
    public override string ToString() => Name;
}

public sealed record MonthOption(int Month, string Name)
{
    public override string ToString() => $"{Month}. {Name}";
}

public sealed record FormatOption(CalendarFormat Format, string Name, string Description)
{
    public override string ToString() => Name;
}

public sealed record ColorOption(string Hex, string Name)
{
    public override string ToString() => Name;
}
