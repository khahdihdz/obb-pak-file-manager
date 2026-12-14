using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using ObbPakManager.Core;

namespace ObbPakManager.App;

public partial class MainWindow : Window
{
    private const int TextPreviewCap = 512 * 1024;
    private const int HexPreviewCap = 4 * 1024;
    private const long ImagePreviewCap = 32L * 1024 * 1024;

    private static readonly HashSet<string> ImageExts = new(StringComparer.OrdinalIgnoreCase)
        { ".png", ".jpg", ".jpeg", ".gif", ".bmp", ".webp" };
    private static readonly HashSet<string> VideoExts = new(StringComparer.OrdinalIgnoreCase)
        { ".mp4", ".mkv", ".webm", ".mov", ".avi" };
    private static readonly HashSet<string> TextExts = new(StringComparer.OrdinalIgnoreCase)
        { ".txt", ".json", ".ini", ".xml", ".csv", ".md", ".log", ".cfg", ".properties", ".uplugin" };

    private sealed class WorkItem
    {
        public required string Name { get; set; }
        public ZipEntryInfo? Original { get; init; }
        public string? ReplacementPath { get; set; }
        public bool Deleted { get; set; }
        public bool IsNew => Original is null;
        public long Size => ReplacementPath is not null
            ? new FileInfo(ReplacementPath).Length
            : Original?.Size ?? 0;
        public string Status =>
            Deleted ? "Đã xoá" :
            IsNew ? "Mới" :
            ReplacementPath is not null ? "Đã thay" :
            Name != Original!.Name ? "Đổi tên" : "";
    }

    private sealed class Session
    {
        public required ArchiveKind Kind { get; init; }
        public required string DisplayName { get; init; }
        public required Stream Stream { get; init; }
        public string? SourcePath { get; init; }
        public string? TempFilePath { get; init; }
        public ZipInfo? Zip { get; init; }
        public PakInfo? Pak { get; init; }
        public Session? Parent { get; init; }
        public List<WorkItem> WorkItems { get; } = new();
    }

    private sealed class RowVm : INotifyPropertyChanged
    {
        public required string DisplayName { get; init; }
        public required string FullPath { get; init; }
        public bool IsFolder { get; init; }
        public long SortSize { get; init; }
        public string SizeText { get; init; } = "";
        public string CompressedText { get; init; } = "";
        public string MethodText { get; init; } = "";
        public string OffsetText { get; init; } = "";
        public string StatusText { get; init; } = "";
        public WorkItem? Work { get; init; }
        public PakEntryInfo? PakEntry { get; init; }

        private string _crcText = "";
        public string CrcText
        {
            get => _crcText;
            set { _crcText = value; OnPropertyChanged(); }
        }

        public event PropertyChangedEventHandler? PropertyChanged;
        private void OnPropertyChanged([CallerMemberName] string? name = null)
            => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    private Session? _session;
    private string _currentFolder = "";
    private CancellationTokenSource? _cts;
    private int _previewVersion;
    private RowVm? _previewRow;
    private readonly Dictionary<WorkItem, string> _crcResults = new();

    public MainWindow()
    {
        InitializeComponent();
        SortBox.ItemsSource = new[] { "Tên (A→Z)", "Tên (Z→A)", "Kích thước tăng dần", "Kích thước giảm dần" };
        SortBox.SelectedIndex = 0;
        ExtensionFilter.ItemsSource = new[] { "Tất cả" };
        ExtensionFilter.SelectedIndex = 0;

        OpenButton.Click += async (_, _) => await OpenFileDialogAsync();
        BackButton.Click += (_, _) => GoBackToParent();
        UpButton.Click += (_, _) => GoUpFolder();
        ExtractButton.Click += async (_, _) => await ExtractAsync(selectedOnly: true);
        ExtractAllButton.Click += async (_, _) => await ExtractAsync(selectedOnly: false);
        OpenPakButton.Click += async (_, _) => await OpenNestedPakAsync();
        ReplaceButton.Click += async (_, _) => await ReplaceSelectedAsync();
        AddButton.Click += async (_, _) => await AddFilesAsync();
        RenameButton.Click += async (_, _) => await RenameSelectedAsync();
        DeleteButton.Click += (_, _) => DeleteSelected();
        ResetButton.Click += (_, _) => ResetChanges();
        SaveAsButton.Click += async (_, _) => await SaveAsAsync();
        VerifyButton.Click += async (_, _) => await VerifyCrcAsync();
        CancelButton.Click += (_, _) => _cts?.Cancel();
        PlayVideoButton.Click += async (_, _) => await PlayVideoAsync();

        SearchBox.TextChanged += (_, _) => RefreshRows();
        ExtensionFilter.SelectionChanged += (_, _) => RefreshRows();
        SortBox.SelectionChanged += (_, _) => RefreshRows();
        EntryGrid.SelectionChanged += async (_, _) => await PreviewSelectionAsync();
        EntryGrid.DoubleTapped += async (_, _) =>
        {
            if (EntryGrid.SelectedItem is RowVm { IsFolder: true } row)
            {
                _currentFolder = row.FullPath;
                RefreshRows();
            }
            else if (EntryGrid.SelectedItem is RowVm row2 && row2.FullPath.EndsWith(".pak", StringComparison.OrdinalIgnoreCase))
            {
                await OpenNestedPakAsync();
            }
        };
        AddHandler(DragDrop.DropEvent, OnDrop);
        Closed += (_, _) => DisposeSessionChain(_session);
    }

    // ---------- Mở file ----------

    private async Task OpenFileDialogAsync()
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Mở file ZIP/APK/OBB/Pak",
            AllowMultiple = false,
            FileTypeFilter = new[]
            {
                new FilePickerFileType("Archive (ZIP/APK/OBB/Pak)")
                {
                    Patterns = new[] { "*.zip", "*.apk", "*.obb", "*.pak", "*.png", "*.*" },
                },
            },
        });
        if (files.Count == 0) return;
        string? path = files[0].TryGetLocalPath();
        if (path is null)
        {
            SetStatus("Không lấy được đường dẫn file trên đĩa.");
            return;
        }
        await OpenPathAsync(path);
    }

    private async void OnDrop(object? sender, DragEventArgs e)
    {
        var files = e.DataTransfer.TryGetFiles()?.ToList();
        if (files is null || files.Count == 0) return;
        string? path = files[0].TryGetLocalPath();
        if (path is not null)
            await OpenPathAsync(path);
    }

    private async Task OpenPathAsync(string path)
    {
        await RunOperationAsync(async ct =>
        {
            var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                bufferSize: 1024 * 1024, useAsync: true);
            try
            {
                var kind = await ArchiveDetector.DetectAsync(stream, ct);
                Session session = kind switch
                {
                    ArchiveKind.Zip => await CreateZipSessionAsync(stream, Path.GetFileName(path), path, ct),
                    ArchiveKind.Pak => await CreatePakSessionAsync(stream, Path.GetFileName(path), path, null, null, ct),
                    _ => throw new InvalidDataException(
                        "Không nhận diện được file: không phải ZIP (thiếu End of Central Directory) và không phải Pak (thiếu footer)."),
                };
                DisposeSessionChain(_session);
                _session = session;
                _currentFolder = "";
                _crcResults.Clear();
                SearchBox.Text = "";
                PopulateExtensionFilter();
                RefreshRows();
                RefreshChanges();
                SetStatus($"Đã mở {session.DisplayName}.");
            }
            catch
            {
                await stream.DisposeAsync();
                throw;
            }
        }, "Đang mở file…");
    }

    private static async Task<Session> CreateZipSessionAsync(
        Stream stream, string displayName, string? sourcePath, CancellationToken ct)
    {
        var zip = await ZipArchive.ReadAsync(stream, ct);
        var session = new Session
        {
            Kind = ArchiveKind.Zip,
            DisplayName = displayName,
            Stream = stream,
            SourcePath = sourcePath,
            Zip = zip,
        };
        foreach (var entry in zip.Entries)
            session.WorkItems.Add(new WorkItem { Name = entry.Name, Original = entry });
        return session;
    }

    private static async Task<Session> CreatePakSessionAsync(
        Stream stream, string displayName, string? sourcePath, string? tempFilePath,
        Session? parent, CancellationToken ct)
    {
        var pak = await PakArchive.ReadAsync(stream, ct);
        return new Session
        {
            Kind = ArchiveKind.Pak,
            DisplayName = displayName,
            Stream = stream,
            SourcePath = sourcePath,
            TempFilePath = tempFilePath,
            Pak = pak,
            Parent = parent,
        };
    }

    private static void DisposeSessionChain(Session? session)
    {
        while (session is not null)
        {
            var parent = session.Parent;
            session.Stream.Dispose();
            if (session.TempFilePath is not null)
            {
                try { File.Delete(session.TempFilePath); } catch { /* file tạm, bỏ qua */ }
            }
            session = parent;
        }
    }

    private void GoBackToParent()
    {
        if (_session?.Parent is null) return;
        var current = _session;
        _session = current.Parent;
        current.Stream.Dispose();
        if (current.TempFilePath is not null)
        {
            try { File.Delete(current.TempFilePath); } catch { /* bỏ qua */ }
        }
        _currentFolder = "";
        PopulateExtensionFilter();
        RefreshRows();
        RefreshChanges();
        SetStatus($"Đã quay lại {_session.DisplayName}.");
    }

    private async Task OpenNestedPakAsync()
    {
        if (_session?.Kind != ArchiveKind.Zip) return;
        var selected = SelectedRows().Where(r => !r.IsFolder).ToList();
        if (selected.Count != 1 || selected[0].Work?.Original is null)
        {
            SetStatus("Chọn đúng một entry .pak để mở.");
            return;
        }
        var entry = selected[0].Work!.Original!;
        var parent = _session;
        await RunOperationAsync(async ct =>
        {
            Session pakSession;
            if (entry.Method == 0 && !entry.Encrypted)
            {
                // Đọc trực tiếp slice trong OBB, không trích xuất.
                long dataOffset = await ZipArchive.GetDataOffsetAsync(parent.Stream, entry, ct);
                var sub = new SubStream(parent.Stream, dataOffset, entry.Size);
                try
                {
                    pakSession = await CreatePakSessionAsync(sub, entry.Name, null, null, parent, ct);
                }
                catch
                {
                    sub.Dispose();
                    throw;
                }
            }
            else
            {
                string temp = Path.Combine(Path.GetTempPath(), "ObbPakManager",
                    Guid.NewGuid().ToString("N") + ".pak");
                Directory.CreateDirectory(Path.GetDirectoryName(temp)!);
                await using (var dst = File.Create(temp))
                    await ZipArchive.ExtractAsync(parent.Stream, entry, dst, null, ct);
                var fs = new FileStream(temp, FileMode.Open, FileAccess.Read, FileShare.Read,
                    1024 * 1024, useAsync: true);
                pakSession = await CreatePakSessionAsync(fs, entry.Name, null, temp, parent, ct);
            }
            _session = pakSession;
            _currentFolder = "";
            SearchBox.Text = "";
            PopulateExtensionFilter();
            RefreshRows();
            RefreshChanges();
            SetStatus($"Đã mở Pak lồng nhau {entry.Name}: {pakSession.Pak!.Entries.Count:N0} entry.");
        }, "Đang mở Pak…");
    }

    // ---------- Danh sách / thư mục ----------

    private void GoUpFolder()
    {
        if (_currentFolder.Length == 0) return;
        string trimmed = _currentFolder.TrimEnd('/');
        int idx = trimmed.LastIndexOf('/');
        _currentFolder = idx < 0 ? "" : trimmed[..(idx + 1)];
        RefreshRows();
    }

    private IEnumerable<(string Path, long Size, long Compressed, string Method, string Crc, long Offset,
        string Status, WorkItem? Work, PakEntryInfo? PakEntry)> AllEntries()
    {
        if (_session is null) yield break;
        if (_session.Kind == ArchiveKind.Zip)
        {
            foreach (var w in _session.WorkItems.Where(w => !w.Deleted && !w.Name.EndsWith('/')))
            {
                yield return (w.Name, w.Size,
                    w.ReplacementPath is not null ? w.Size : w.Original!.CompressedSize,
                    w.ReplacementPath is not null ? "Stored" : w.Original!.MethodName,
                    w.Original is not null && w.ReplacementPath is null
                        ? (_crcResults.TryGetValue(w, out string? r) ? r : $"0x{w.Original.Crc:X8}")
                        : "(mới)",
                    w.Original?.LocalOffset ?? 0, w.Status, w, null);
            }
        }
        else if (_session.Pak is not null)
        {
            foreach (var e in _session.Pak.Entries)
            {
                yield return (e.Path, e.Size, e.CompressedSize, e.Compression,
                    e.Encrypted ? "mã hoá" : "", e.Offset,
                    e.Compression == "OODLE" ? "Oodle: metadata" : "", null, e);
            }
        }
    }

    private void PopulateExtensionFilter()
    {
        var exts = AllEntries()
            .Select(e => Path.GetExtension(e.Path).ToLowerInvariant())
            .Where(x => x.Length > 0)
            .Distinct()
            .OrderBy(x => x)
            .ToList();
        var items = new List<string> { "Tất cả" };
        items.AddRange(exts);
        ExtensionFilter.ItemsSource = items;
        ExtensionFilter.SelectedIndex = 0;
    }

    private void RefreshRows()
    {
        if (_session is null)
        {
            EntryGrid.ItemsSource = null;
            UpdateButtons();
            return;
        }

        string search = SearchBox.Text?.Trim() ?? "";
        string extFilter = ExtensionFilter.SelectedItem as string ?? "Tất cả";
        var all = AllEntries().ToList();
        var rows = new List<RowVm>();

        if (search.Length > 0)
        {
            foreach (var e in all.Where(e => e.Path.Contains(search, StringComparison.OrdinalIgnoreCase)))
                rows.Add(ToRow(e, e.Path));
        }
        else
        {
            var folders = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var e in all)
            {
                if (!e.Path.StartsWith(_currentFolder, StringComparison.OrdinalIgnoreCase)) continue;
                string rest = e.Path[_currentFolder.Length..];
                int slash = rest.IndexOf('/');
                if (slash >= 0)
                    folders.Add(_currentFolder + rest[..(slash + 1)]);
                else
                    rows.Add(ToRow(e, rest));
            }
            foreach (string folder in folders)
            {
                rows.Insert(0, new RowVm
                {
                    DisplayName = "▸ " + folder[_currentFolder.Length..],
                    FullPath = folder,
                    IsFolder = true,
                    SortSize = -1,
                });
            }
            // Thư mục luôn lên đầu, giữ thứ tự tên trong nhóm thư mục.
            var folderRows = rows.Where(r => r.IsFolder).OrderBy(r => r.DisplayName).ToList();
            var fileRows = rows.Where(r => !r.IsFolder).ToList();
            rows = folderRows.Concat(SortRows(fileRows)).ToList();
            EntryGrid.ItemsSource = ApplyExtensionFilter(rows, extFilter);
            UpdateStats(all.Count);
            UpdateButtons();
            return;
        }

        EntryGrid.ItemsSource = ApplyExtensionFilter(SortRows(rows), extFilter);
        UpdateStats(all.Count);
        UpdateButtons();
    }

    private List<RowVm> ApplyExtensionFilter(List<RowVm> rows, string extFilter)
    {
        if (extFilter == "Tất cả") return rows;
        return rows.Where(r => r.IsFolder ||
            Path.GetExtension(r.FullPath).Equals(extFilter, StringComparison.OrdinalIgnoreCase)).ToList();
    }

    private List<RowVm> SortRows(List<RowVm> rows) => SortBox.SelectedIndex switch
    {
        1 => rows.OrderByDescending(r => r.DisplayName, StringComparer.OrdinalIgnoreCase).ToList(),
        2 => rows.OrderBy(r => r.SortSize).ToList(),
        3 => rows.OrderByDescending(r => r.SortSize).ToList(),
        _ => rows.OrderBy(r => r.DisplayName, StringComparer.OrdinalIgnoreCase).ToList(),
    };

    private RowVm ToRow(
        (string Path, long Size, long Compressed, string Method, string Crc, long Offset,
            string Status, WorkItem? Work, PakEntryInfo? PakEntry) e,
        string displayName)
        => new()
        {
            DisplayName = displayName,
            FullPath = e.Path,
            SortSize = e.Size,
            SizeText = FormatBytes(e.Size),
            CompressedText = FormatBytes(e.Compressed),
            MethodText = e.Method,
            CrcText = e.Crc,
            OffsetText = e.Offset.ToString("N0"),
            StatusText = e.Status,
            Work = e.Work,
            PakEntry = e.PakEntry,
        };

    private void UpdateStats(int totalEntries)
    {
        if (_session is null) return;
        string folderText = _currentFolder.Length == 0 ? "/" : "/" + _currentFolder;
        if (_session.Kind == ArchiveKind.Zip && _session.Zip is not null)
        {
            int stored = _session.Zip.Entries.Count(e => e.Method == 0);
            int deflate = _session.Zip.Entries.Count(e => e.Method == 8);
            StatsText.Text =
                $"{_session.DisplayName} — ZIP{(_session.Zip.IsZip64 ? "64" : "")}, {totalEntries:N0} file " +
                $"(Stored {stored:N0}, Deflate {deflate:N0}, khác {_session.Zip.Entries.Count - stored - deflate:N0}) — thư mục: {folderText}";
        }
        else if (_session.Pak is not null)
        {
            var pak = _session.Pak;
            StatsText.Text =
                $"{_session.DisplayName} — Unreal Pak bản lưu {pak.StoredVersion}, mount {pak.MountPoint}, " +
                $"{totalEntries:N0} entry (NONE {pak.Entries.Count(e => e.Compression == "NONE"):N0}, " +
                $"OODLE {pak.Entries.Count(e => e.Compression == "OODLE"):N0}) — thư mục: {folderText}";
        }
    }

    private List<RowVm> SelectedRows()
        => EntryGrid.SelectedItems?.Cast<RowVm>().ToList() ?? new List<RowVm>();

    private void UpdateButtons()
    {
        bool hasSession = _session is not null;
        bool isZip = _session?.Kind == ArchiveKind.Zip;
        BackButton.IsEnabled = _session?.Parent is not null;
        ExtractButton.IsEnabled = hasSession;
        ExtractAllButton.IsEnabled = hasSession;
        OpenPakButton.IsEnabled = isZip;
        ReplaceButton.IsEnabled = isZip;
        AddButton.IsEnabled = isZip;
        RenameButton.IsEnabled = isZip;
        DeleteButton.IsEnabled = isZip;
        ResetButton.IsEnabled = isZip;
        SaveAsButton.IsEnabled = isZip;
        VerifyButton.IsEnabled = isZip;
    }

    // ---------- Xem trước ----------

    private async Task PreviewSelectionAsync()
    {
        int version = ++_previewVersion;
        var selected = SelectedRows().Where(r => !r.IsFolder).ToList();
        _previewRow = selected.Count == 1 ? selected[0] : null;
        PlayVideoButton.IsVisible = false;
        PreviewImage.IsVisible = false;
        PreviewImage.Source = null;
        PreviewText.Text = "";
        PreviewNote.Text = "";
        if (_previewRow is null || _session is null)
        {
            PreviewTitle.Text = selected.Count > 1
                ? $"Đã chọn {selected.Count} mục."
                : "Chọn một file để xem thông tin.";
            PreviewInfo.Text = "";
            return;
        }

        var row = _previewRow;
        string ext = Path.GetExtension(row.FullPath);
        PreviewTitle.Text = row.FullPath;
        PreviewInfo.Text =
            $"Kích thước: {row.SizeText} • Nén: {row.CompressedText} • {row.MethodText} • Offset: {row.OffsetText}" +
            (row.CrcText.Length > 0 ? $" • CRC32: {row.CrcText}" : "");

        try
        {
            if (VideoExts.Contains(ext))
            {
                PlayVideoButton.IsVisible = true;
                PlayVideoButton.Content =
                    $"Trích xuất tạm ({row.SizeText}) & mở bằng trình phát mặc định";
                PreviewNote.Text = "Video không phát trực tiếp trong archive; bấm nút để trích xuất ra thư mục tạm rồi mở bằng trình phát mặc định của hệ điều hành.";
                return;
            }
            if (row.PakEntry?.Compression == "OODLE")
            {
                PreviewNote.Text = PakArchive.OodleMessage;
                PreviewText.Text =
                    $"offset={row.PakEntry.Offset:N0}\nsize={row.PakEntry.Size:N0}\ncompressed={row.PakEntry.CompressedSize:N0}\nblocks={row.PakEntry.Blocks.Count}";
                return;
            }
            if (ImageExts.Contains(ext) && row.SortSize <= ImagePreviewCap)
            {
                byte[] data = await ReadEntryBytesAsync(row, (int)Math.Min(row.SortSize, ImagePreviewCap));
                if (version != _previewVersion) return;
                PreviewImage.Source = new Bitmap(new MemoryStream(data));
                PreviewImage.IsVisible = true;
                return;
            }
            if (TextExts.Contains(ext))
            {
                byte[] data = await ReadEntryPrefixAsync(row, TextPreviewCap);
                if (version != _previewVersion) return;
                PreviewText.Text = Encoding.UTF8.GetString(data);
                if (row.SortSize > TextPreviewCap)
                    PreviewNote.Text = $"Chỉ hiển thị {TextPreviewCap / 1024} KB đầu của file {row.SizeText}.";
                return;
            }
            byte[] hex = await ReadEntryPrefixAsync(row, HexPreviewCap);
            if (version != _previewVersion) return;
            PreviewText.Text = ToHexDump(hex);
            PreviewNote.Text = $"Hex {Math.Min(HexPreviewCap, row.SortSize):N0} byte đầu.";
        }
        catch (Exception ex)
        {
            if (version == _previewVersion)
                PreviewNote.Text = ex.Message;
        }
    }

    private async Task<byte[]> ReadEntryPrefixAsync(RowVm row, int maxBytes)
    {
        if (_session is null) return Array.Empty<byte>();
        if (row.Work?.ReplacementPath is not null)
        {
            await using var fs = File.OpenRead(row.Work.ReplacementPath);
            byte[] buf = new byte[Math.Min(maxBytes, fs.Length)];
            await fs.ReadExactlyAsync(buf);
            return buf;
        }
        if (row.Work?.Original is not null)
            return await ZipArchive.ReadPrefixAsync(_session.Stream, row.Work.Original, maxBytes);
        if (row.PakEntry is not null)
            return await PakArchive.ReadPrefixAsync(_session.Stream, row.PakEntry, maxBytes);
        return Array.Empty<byte>();
    }

    private async Task<byte[]> ReadEntryBytesAsync(RowVm row, int maxBytes)
        => await ReadEntryPrefixAsync(row, maxBytes);

    private static string ToHexDump(byte[] data)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < data.Length; i += 16)
        {
            sb.Append($"{i:X8}  ");
            for (int j = 0; j < 16; j++)
                sb.Append(i + j < data.Length ? $"{data[i + j]:X2} " : "   ");
            sb.Append(" |");
            for (int j = 0; j < 16 && i + j < data.Length; j++)
            {
                byte b = data[i + j];
                sb.Append(b is >= 32 and < 127 ? (char)b : '.');
            }
            sb.AppendLine("|");
        }
        return sb.ToString();
    }

    private async Task PlayVideoAsync()
    {
        if (_previewRow is null || _session is null) return;
        var row = _previewRow;
        await RunOperationAsync(async ct =>
        {
            string dir = Path.Combine(Path.GetTempPath(), "ObbPakManager", "preview");
            Directory.CreateDirectory(dir);
            string temp = Path.Combine(dir, Path.GetFileName(row.FullPath));
            await ExtractRowToFileAsync(row, temp, null, ct);
            Process.Start(new ProcessStartInfo(temp) { UseShellExecute = true });
            SetStatus($"Đã trích xuất tạm {temp} và mở bằng trình phát mặc định.");
        }, "Đang trích xuất video tạm…");
    }

    // ---------- Trích xuất ----------

    private async Task ExtractRowToFileAsync(
        RowVm row, string destinationPath, IProgress<ArchiveProgress>? progress, CancellationToken ct)
    {
        if (_session is null) return;
        Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
        await using var dst = File.Create(destinationPath);
        if (row.Work?.ReplacementPath is not null)
        {
            await using var src = File.OpenRead(row.Work.ReplacementPath);
            await src.CopyToAsync(dst, ct);
        }
        else if (row.Work?.Original is not null)
        {
            await ZipArchive.ExtractAsync(_session.Stream, row.Work.Original, dst, progress, ct);
        }
        else if (row.PakEntry is not null)
        {
            await PakArchive.ExtractAsync(_session.Stream, row.PakEntry, dst, progress, ct);
        }
    }

    private static string SafeCombine(string root, string entryPath)
    {
        string[] parts = entryPath.Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Where(p => p != ".." && p != ".")
            .ToArray();
        return Path.Combine(new[] { root }.Concat(parts).ToArray());
    }

    private async Task ExtractAsync(bool selectedOnly)
    {
        if (_session is null) return;
        var rows = selectedOnly
            ? SelectedRows().Where(r => !r.IsFolder).ToList()
            : AllEntries().Select(e => ToRow(e, e.Path)).ToList();
        if (rows.Count == 0)
        {
            SetStatus(selectedOnly ? "Chưa chọn mục nào để trích xuất." : "Không có entry nào.");
            return;
        }
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Chọn thư mục đích để trích xuất",
            AllowMultiple = false,
        });
        if (folders.Count == 0) return;
        string? root = folders[0].TryGetLocalPath();
        if (root is null) return;

        await RunOperationAsync(async ct =>
        {
            long total = rows.Sum(r => Math.Max(r.SortSize, 0));
            long doneBase = 0;
            int ok = 0;
            var errors = new List<string>();
            foreach (var row in rows)
            {
                ct.ThrowIfCancellationRequested();
                long baseAtStart = doneBase;
                var progress = new Progress<ArchiveProgress>(p =>
                    ReportProgress(baseAtStart + p.Done, total, $"Trích xuất: {row.FullPath}"));
                try
                {
                    await ExtractRowToFileAsync(row, SafeCombine(root, row.FullPath), progress, ct);
                    ok++;
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    errors.Add($"{row.FullPath}: {ex.Message}");
                }
                doneBase += Math.Max(row.SortSize, 0);
                ReportProgress(doneBase, total, $"Trích xuất: {row.FullPath}");
            }
            SetStatus(errors.Count == 0
                ? $"Đã trích xuất {ok:N0} file vào {root}."
                : $"Trích xuất xong {ok:N0} file, lỗi {errors.Count:N0}: {string.Join(" | ", errors.Take(3))}");
        }, "Đang trích xuất…");
    }

    // ---------- Chỉnh sửa ZIP ----------

    private async Task ReplaceSelectedAsync()
    {
        if (_session?.Kind != ArchiveKind.Zip) return;
        var selected = SelectedRows().Where(r => !r.IsFolder && r.Work is not null).ToList();
        if (selected.Count != 1)
        {
            SetStatus("Chọn đúng một entry để thay thế.");
            return;
        }
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = $"Chọn file thay thế cho {selected[0].FullPath}",
            AllowMultiple = false,
        });
        if (files.Count == 0) return;
        string? path = files[0].TryGetLocalPath();
        if (path is null) return;
        selected[0].Work!.ReplacementPath = path;
        RefreshRows();
        RefreshChanges();
        SetStatus($"Sẽ thay {selected[0].FullPath} bằng {path} khi lưu file mới.");
    }

    private async Task AddFilesAsync()
    {
        if (_session?.Kind != ArchiveKind.Zip) return;
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Chọn file để thêm vào thư mục hiện tại",
            AllowMultiple = true,
        });
        if (files.Count == 0) return;
        foreach (var file in files)
        {
            string? path = file.TryGetLocalPath();
            if (path is null) continue;
            string name = _currentFolder + Path.GetFileName(path);
            var existing = _session.WorkItems.FirstOrDefault(w => w.Name == name && !w.Deleted);
            if (existing is not null)
                existing.ReplacementPath = path;
            else
                _session.WorkItems.Add(new WorkItem { Name = name, ReplacementPath = path });
        }
        PopulateExtensionFilter();
        RefreshRows();
        RefreshChanges();
        SetStatus($"Đã thêm {files.Count} file vào danh sách thay đổi.");
    }

    private async Task RenameSelectedAsync()
    {
        if (_session?.Kind != ArchiveKind.Zip) return;
        var selected = SelectedRows().Where(r => !r.IsFolder && r.Work is not null).ToList();
        if (selected.Count != 1)
        {
            SetStatus("Chọn đúng một entry để đổi tên.");
            return;
        }
        string? newName = await ShowInputDialogAsync("Đổi tên entry", selected[0].FullPath);
        if (string.IsNullOrWhiteSpace(newName) || newName == selected[0].FullPath) return;
        selected[0].Work!.Name = newName.Trim().Replace('\\', '/');
        RefreshRows();
        RefreshChanges();
    }

    private void DeleteSelected()
    {
        if (_session?.Kind != ArchiveKind.Zip) return;
        var selected = SelectedRows().Where(r => !r.IsFolder && r.Work is not null).ToList();
        foreach (var row in selected)
        {
            if (row.Work!.IsNew)
                _session.WorkItems.Remove(row.Work);
            else
                row.Work.Deleted = true;
        }
        RefreshRows();
        RefreshChanges();
        SetStatus($"Đã đánh dấu xoá {selected.Count} mục (áp dụng khi lưu file mới).");
    }

    private void ResetChanges()
    {
        if (_session?.Kind != ArchiveKind.Zip || _session.Zip is null) return;
        _session.WorkItems.Clear();
        foreach (var entry in _session.Zip.Entries)
            _session.WorkItems.Add(new WorkItem { Name = entry.Name, Original = entry });
        _crcResults.Clear();
        PopulateExtensionFilter();
        RefreshRows();
        RefreshChanges();
        SetStatus("Đã hoàn tác mọi thay đổi chưa lưu.");
    }

    private void RefreshChanges()
    {
        var changes = new List<string>();
        if (_session?.Kind == ArchiveKind.Zip)
        {
            foreach (var w in _session.WorkItems)
            {
                if (w.Deleted) changes.Add($"Xoá: {w.Name}");
                else if (w.IsNew) changes.Add($"Thêm: {w.Name} ← {w.ReplacementPath}");
                else if (w.ReplacementPath is not null) changes.Add($"Thay: {w.Name} ← {w.ReplacementPath}");
                else if (w.Name != w.Original!.Name) changes.Add($"Đổi tên: {w.Original.Name} → {w.Name}");
            }
        }
        ChangesList.ItemsSource = changes.Count > 0
            ? changes
            : new List<string> { "(chưa có thay đổi)" };
    }

    private async Task SaveAsAsync()
    {
        if (_session?.Kind != ArchiveKind.Zip) return;
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Lưu archive mới",
            SuggestedFileName = _session.DisplayName,
            DefaultExtension = Path.GetExtension(_session.DisplayName).TrimStart('.'),
        });
        if (file is null) return;
        string? destination = file.TryGetLocalPath();
        if (destination is null) return;
        if (_session.SourcePath is not null &&
            string.Equals(Path.GetFullPath(destination), Path.GetFullPath(_session.SourcePath),
                StringComparison.OrdinalIgnoreCase))
        {
            SetStatus("Không ghi đè trực tiếp file đang mở — hãy chọn tên khác, kiểm tra xong rồi tự thay thế.");
            return;
        }

        var session = _session;
        var items = session.WorkItems
            .Where(w => !w.Deleted)
            .Select(w => new ZipRebuildItem
            {
                Name = w.Name,
                Original = w.Original,
                ReplacementPath = w.ReplacementPath,
            })
            .ToList();
        await RunOperationAsync(async ct =>
        {
            string temp = destination + ".tmp-" + Guid.NewGuid().ToString("N");
            try
            {
                var progress = new Progress<ArchiveProgress>(p => ReportProgress(p.Done, p.Total, p.Label));
                (long bytes, int entries) result;
                await using (var dst = new FileStream(temp, FileMode.CreateNew, FileAccess.Write,
                                 FileShare.None, 1024 * 1024, useAsync: true))
                {
                    result = await ZipArchive.RebuildAsync(session.Stream, items, dst, progress, ct);
                }
                File.Move(temp, destination, overwrite: true);
                SetStatus($"Đã lưu {destination}: {result.entries:N0} entry, {FormatBytes(result.bytes)}.");
            }
            catch
            {
                try { File.Delete(temp); } catch { /* bỏ qua */ }
                throw;
            }
        }, "Đang dựng lại archive…");
    }

    private async Task VerifyCrcAsync()
    {
        if (_session?.Kind != ArchiveKind.Zip) return;
        var selected = SelectedRows()
            .Where(r => r.Work?.Original is not null && r.Work.ReplacementPath is null)
            .Select(r => r.Work!)
            .ToList();
        var targets = selected.Count > 0
            ? selected
            : _session.WorkItems.Where(w => !w.Deleted && w.Original is not null && w.ReplacementPath is null).ToList();
        var session = _session;
        await RunOperationAsync(async ct =>
        {
            int ok = 0, fail = 0;
            foreach (var work in targets)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var progress = new Progress<ArchiveProgress>(p =>
                        ReportProgress(p.Done, p.Total, $"Kiểm CRC32: {work.Name}"));
                    var (passed, actual) = await ZipArchive.VerifyCrcAsync(
                        session.Stream, work.Original!, progress, ct);
                    _crcResults[work] = passed
                        ? $"0x{work.Original!.Crc:X8} ✓"
                        : $"0x{actual:X8} ✗ (gốc 0x{work.Original!.Crc:X8})";
                    if (passed) ok++; else fail++;
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    _crcResults[work] = "lỗi: " + ex.Message;
                    fail++;
                }
            }
            RefreshRows();
            SetStatus($"Kiểm CRC32 xong: đúng {ok:N0}, sai/lỗi {fail:N0} trên {targets.Count:N0} entry.");
        }, "Đang kiểm CRC32…");
    }

    // ---------- Tiện ích ----------

    private async Task<string?> ShowInputDialogAsync(string title, string initial)
    {
        var textBox = new TextBox { Text = initial, MinWidth = 420 };
        var ok = new Button { Content = "OK", IsDefault = true };
        var cancel = new Button { Content = "Huỷ", IsCancel = true };
        var dialog = new Window
        {
            Title = title,
            SizeToContent = SizeToContent.WidthAndHeight,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel
            {
                Margin = new Avalonia.Thickness(12),
                Spacing = 10,
                Children =
                {
                    textBox,
                    new StackPanel
                    {
                        Orientation = Avalonia.Layout.Orientation.Horizontal,
                        HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
                        Spacing = 8,
                        Children = { ok, cancel },
                    },
                },
            },
        };
        ok.Click += (_, _) => dialog.Close(textBox.Text);
        cancel.Click += (_, _) => dialog.Close(null);
        return await dialog.ShowDialog<string?>(this);
    }

    private async Task RunOperationAsync(Func<CancellationToken, Task> action, string busyLabel)
    {
        if (_cts is not null)
        {
            SetStatus("Đang có tác vụ chạy — chờ xong hoặc bấm Huỷ.");
            return;
        }
        _cts = new CancellationTokenSource();
        CancelButton.IsEnabled = true;
        SetStatus(busyLabel);
        Progress.Value = 0;
        try
        {
            await action(_cts.Token);
        }
        catch (OperationCanceledException)
        {
            SetStatus("Đã huỷ tác vụ.");
        }
        catch (Exception ex)
        {
            SetStatus("Lỗi: " + ex.Message);
        }
        finally
        {
            _cts.Dispose();
            _cts = null;
            CancelButton.IsEnabled = false;
            Progress.Value = 0;
            UpdateButtons();
        }
    }

    private void ReportProgress(long done, long total, string label)
    {
        Progress.Value = total > 0 ? Math.Clamp(done * 100.0 / total, 0, 100) : 0;
        StatusText.Text = $"{label} — {FormatBytes(done)} / {FormatBytes(total)}";
    }

    private void SetStatus(string text) => StatusText.Text = text;

    private static string FormatBytes(long bytes)
    {
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        double value = bytes;
        int unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        return unit == 0 ? $"{bytes:N0} B" : $"{value:N2} {units[unit]}";
    }
}
