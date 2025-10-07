using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;               // labels.json + metrics.json
using System.Threading.Tasks;
using System.Windows.Forms;
using CurrencyClassifier.Core;        // твоята Core библиотека

namespace App.WinForms
{
    public partial class Form1 : Form
    {
        // --- Пътища до модел/етикети/метрики (до .exe) ---
        private readonly string _modelPath = Path.Combine(AppContext.BaseDirectory, "models", "model.zip");
        private readonly string _labelsPath = Path.Combine(AppContext.BaseDirectory, "models", "labels.json");
        private readonly string _metricsJson = Path.Combine(AppContext.BaseDirectory, "models", "metrics.json");          // опционално
        private readonly string _metricsTxt = Path.Combine(AppContext.BaseDirectory, "models", "metrics_summary.txt");   // опционално

        // --- Папки за демо и резултати ---
        private readonly string _demoDir;
        private readonly string _resultsDir;

        // --- Разпознавач от Core ---
        private CurrencyRecognizer? _recognizer;

        // --- Първичен бутон: текст и цветове ---
        private readonly string _btnTextDefault = "Open image and recognize";
        private readonly string _btnTextBusy = "Recognizing…";
        private readonly Color _btnColorDefault = Color.FromArgb(26, 115, 232);
        private readonly Color _btnColorHover = Color.FromArgb(16, 105, 222);
        private readonly Color _btnColorBusy = Color.FromArgb(255, 145, 0);

        // --- Top-5 визуализация ---
        private TableLayoutPanel _top5Grid = null!;
        private readonly Label[] _top5Name = new Label[5];
        private readonly FancyBar[] _top5Bar = new FancyBar[5];
        private readonly Label[] _top5Pct = new Label[5];

        // --- Шрифтове за Top-5 ---
        private readonly Font _fontRegular = new("Segoe UI", 10f, FontStyle.Regular);
        private readonly Font _fontBold = new("Segoe UI", 10f, FontStyle.Bold);

        // --- Състояние на последен batch (за CSV) ---
        private record BatchRow(string File, string? TrueLabel, string Pred, float Conf);
        private readonly List<BatchRow> _lastBatch = new();
        private string? _lastBatchRoot;

        // --- Допустими разширения ---
        private static readonly HashSet<string> ImgExts = new(StringComparer.OrdinalIgnoreCase)
            { ".jpg", ".jpeg", ".png", ".bmp" };

        // Запомняме първоначалния ред с метрики (да не го пипаме след batch)
        private string _startupMetricsLine = "Classes: n/a   •   Micro n/a   •   Macro n/a";

        public Form1()
        {
            InitializeComponent();

            // Нека подсказката не обещава Drag & Drop / Ctrl+V
            try { lblDrop.Text = "Use File → Open image…"; } catch { }

            // Корен на solution за демо/резултати
            var root = GetSolutionRoot();
            var dv1 = Path.Combine(root, "demo_visual");
            var dv2 = Path.Combine(root, "demo_visuals");
            _demoDir = Directory.Exists(dv1) ? dv1 : (Directory.Exists(dv2) ? dv2 : root);

            _resultsDir = Path.Combine(root, "results");
            if (!Directory.Exists(_resultsDir)) Directory.CreateDirectory(_resultsDir);

            // Стил на основния бутон
            StylePrimaryButton(btnOpen);
            btnOpen.Text = _btnTextDefault; btnOpen.BackColor = _btnColorDefault;

            // Изграждаме Top-5 панела и зареждаме модела
            BuildTop5Grid();
            TryInitRecognizer();
        }

        // ===================== ИНИЦИАЛИЗАЦИЯ =====================

        private void TryInitRecognizer()
        {
            ClearTop5(); lblPred.Text = ""; lblMetrics.Text = "Loading model…"; SetStatus("Loading model…");
            try
            {
                _recognizer = new CurrencyRecognizer(_modelPath, _labelsPath);

                // 1) Брой класове – първо от labels.json, после fallback от data/splits/*.tsv
                var clsFromLabels = TryCountLabelsFromJson(_labelsPath);
                var clsFromSplits = clsFromLabels ?? TryCountClassesFromSplits();
                int classes = clsFromSplits ?? 0;

                // 2) Тренингови Micro/Macro (ако са записани)
                var (micro, macro) = TryLoadTrainingMetrics();

                if (micro.HasValue && macro.HasValue)
                    _startupMetricsLine = $"{classes} classes   •   Micro {micro.Value:P2}   •   Macro {macro.Value:P2}";
                else if (clsFromSplits.HasValue)
                    _startupMetricsLine = $"{classes} classes   •   Micro n/a   •   Macro n/a";
                else
                    _startupMetricsLine = "Classes: n/a   •   Micro n/a   •   Macro n/a";

                lblMetrics.Text = _startupMetricsLine;
                SetStatus("Model is ready. Use File → Open image…");
            }
            catch (Exception ex)
            {
                lblPred.Text = "Model failed to load."; SetStatus("Model is not loaded");
                var msg =
                    "The model could not be loaded.\n" +
                    "Expected files:\n" +
                    $"  • {_modelPath}\n" +
                    $"  • {_labelsPath}\n\n" +
                    "Open the models folder?";
                if (MessageBox.Show(this, msg, "Model is not loaded", MessageBoxButtons.YesNo, MessageBoxIcon.Error) == DialogResult.Yes)
                    try { Process.Start("explorer.exe", Path.GetDirectoryName(_modelPath)!); } catch { }
                Debug.WriteLine(ex);
            }
        }

        // ===================== ЕДИНИЧНО РАЗПОЗНАВАНЕ =====================

        private async void btnOpen_Click(object? sender, EventArgs e)
        {
            if (_recognizer is null) { MessageBox.Show("Model not loaded.", "Error"); return; }

            using var ofd = new OpenFileDialog
            {
                Title = "Select banknote image",
                Filter = "Images|*.jpg;*.jpeg;*.png;*.bmp",
                Multiselect = false,
                InitialDirectory = Directory.Exists(_demoDir) ? _demoDir : null
            };
            if (ofd.ShowDialog(this) != DialogResult.OK) return;
            await PredictAsync(ofd.FileName);
        }

        private async Task PredictAsync(string imagePath)
        {
            // Зареждаме изображение (с EXIF ориентация) в PictureBox
            try
            {
                using var bmp = LoadBitmapRespectingExif(imagePath);
                pic.Image?.Dispose();
                pic.Image = (Bitmap)bmp.Clone();
                lblDrop.Visible = false;
            }
            catch
            {
                pic.ImageLocation = imagePath;
                lblDrop.Visible = false;
            }

            lblPred.Text = "Recognizing…"; ClearTop5(); SetBusy(true);

            try
            {
                var result = await Task.Run(() => _recognizer!.Predict(imagePath));
                string label = GetStr(result, "label") ?? GetStr(result, "Label") ?? "—";
                float prob = GetNum(result, "probability") ?? GetNum(result, "Probability") ?? 0f;

                lblPred.Text = $"Prediction: {label.Replace('_', ' ')}  ({prob:P2})";

                var top5 = GetTop5(result);
                if (top5 is not null) UpdateTop5(top5);

                SetStatus($"File: {Path.GetFileName(imagePath)} • {DateTime.Now:HH:mm:ss}");
            }
            catch (Exception ex)
            {
                lblPred.Text = "Prediction error.";
                MessageBox.Show(ex.Message, "Error");
                SetStatus("Error");
            }
            finally { SetBusy(false); }
        }

        // ===================== BATCH ПО ПАПКА =====================

        private void BtnOpenDemoFolder_Click(object? sender, EventArgs e)
        {
            var root = GetSolutionRoot();
            var dv1 = Path.Combine(root, "demo_visual");
            var dv2 = Path.Combine(root, "demo_visuals");
            var dir = Directory.Exists(dv1) ? dv1 : (Directory.Exists(dv2) ? dv2 : root);
            try { Process.Start("explorer.exe", dir); } catch { }
        }

        private async void BtnOpenBatchFolder_Click(object? sender, EventArgs e)
        {
            var root = GetSolutionRoot();
            var startDir = Path.Combine(root, "demo_samples");
            if (!Directory.Exists(startDir)) { MessageBox.Show("Folder 'demo_samples' was not found."); return; }

            using var fbd = new FolderBrowserDialog
            {
                Description = "Pick a folder for a batch test (a class folder like BGN_50 or the entire 'demo_samples')",
                SelectedPath = startDir,
                ShowNewFolderButton = false
            };
            if (fbd.ShowDialog(this) != DialogResult.OK) return;
            await RunBatchAsync(fbd.SelectedPath);
        }

        private async Task RunBatchAsync(string folder)
        {
            if (_recognizer is null) { MessageBox.Show("Model not loaded.", "Error"); return; }
            if (!Directory.Exists(folder)) { MessageBox.Show("Folder not found:\n" + folder, "Error"); return; }

            bool hasClassSubfolders = Directory.EnumerateDirectories(folder)
                .Any(d => Directory.EnumerateFiles(d, "*.*", SearchOption.TopDirectoryOnly).Any(f => ImgExts.Contains(Path.GetExtension(f))));

            var search = hasClassSubfolders ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly;
            var files = Directory.EnumerateFiles(folder, "*.*", search)
                                 .Where(p => ImgExts.Contains(Path.GetExtension(p)))
                                 .OrderBy(p => p).ToList();
            if (files.Count == 0) { MessageBox.Show("No images in the selected folder."); return; }

            // UI подготовка
            _lastBatch.Clear(); _lastBatchRoot = folder;
            chkDetails.Checked = true; gridBatch.Rows.Clear();
            ClearTop5(); lblPred.Text = "";
            // !!! НЕ пипаме lblMetrics – остава със стартовите стойности
            SetStatus($"Batch: 0/{files.Count}");

            var swTotal = Stopwatch.StartNew();
            await Task.Run(() =>
            {
                int done = 0; var sw = Stopwatch.StartNew();
                foreach (var path in files)
                {
                    var r = _recognizer!.Predict(path);
                    string pred = GetStr(r, "label") ?? GetStr(r, "Label") ?? "—";
                    float prob = GetNum(r, "probability") ?? GetNum(r, "Probability") ?? 0f;

                    string? trueLabel = hasClassSubfolders ? new DirectoryInfo(Path.GetDirectoryName(path)!).Name : null;

                    _lastBatch.Add(new BatchRow(path, trueLabel, pred, prob));
                    done++;
                    BeginInvoke(new Action(() =>
                    {
                        gridBatch.Rows.Add(Path.GetFileName(path), pred.Replace('_', ' '), $"{prob:P2}");
                        SetStatus($"Batch: {done}/{files.Count} • {done / Math.Max(0.0001, sw.Elapsed.TotalSeconds):0.0} img/s");
                    }));
                }
            });
            swTotal.Stop();

            // Ако имаме истина (подпапки) – пресмятаме Micro/Macro само за диалога
            string summaryMetrics = _startupMetricsLine;
            if (_lastBatch.Any(b => b.TrueLabel is not null))
            {
                var (micro, macro, classes) = ComputeMetrics(_lastBatch);
                summaryMetrics = $"{classes} classes   •   Micro {micro:P2}   •   Macro {macro:P2}";
            }

            var ips = files.Count / Math.Max(0.0001, swTotal.Elapsed.TotalSeconds);
            SetStatus($"Batch finished: {files.Count} files • {ips:0.0} img/s");

            MessageBox.Show(this,
                $"{files.Count} files processed\n{summaryMetrics}\nSpeed: {ips:0.0} img/s",
                "Batch summary", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        // ===================== CSV ЕКСПОРТ =====================

        private void BtnExportCsv_Click(object? sender, EventArgs e)
        {
            if (_lastBatch.Count == 0) { MessageBox.Show("No batch results to export.", "Info"); return; }

            if (!Directory.Exists(_resultsDir)) Directory.CreateDirectory(_resultsDir);
            var ts = DateTime.Now.ToString("yyyyMMdd_HHmmss");
            var name = _lastBatchRoot is null ? $"batch_{ts}.csv" : $"batch_{Path.GetFileName(_lastBatchRoot)}_{ts}.csv";
            var path = Path.Combine(_resultsDir, name);

            using var sw = new StreamWriter(path, false);
            var inv = CultureInfo.InvariantCulture;
            sw.WriteLine("File;TrueLabel;Prediction;Confidence");
            foreach (var r in _lastBatch)
                sw.WriteLine($"{Path.GetFileName(r.File)};{r.TrueLabel ?? ""};{r.Pred};{r.Conf.ToString("0.0000", inv)}");

            // Ако имаме истина, добавяме и метрики за този batch
            if (_lastBatch.Any(x => x.TrueLabel is not null))
            {
                var (micro, macro, classes) = ComputeMetrics(_lastBatch);
                sw.WriteLine();
                sw.WriteLine($"Classes;{classes}");
                sw.WriteLine($"Micro;{micro.ToString("0.0000", inv)}");
                sw.WriteLine($"Macro;{macro.ToString("0.0000", inv)}");
            }

            try { Process.Start("explorer.exe", _resultsDir); } catch { }
            SetStatus("CSV exported: " + Path.GetFileName(path));
        }

        // ===================== ПОМОЩНИ =====================

        private static string GetSolutionRoot()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null)
            {
                bool ok = Directory.Exists(Path.Combine(dir.FullName, "demo_visual")) ||
                          Directory.Exists(Path.Combine(dir.FullName, "demo_visuals")) ||
                          Directory.Exists(Path.Combine(dir.FullName, "demo_samples")) ||
                          File.Exists(Path.Combine(dir.FullName, "CurrencyRecognizer.sln"));
                if (ok) return dir.FullName;
                dir = dir.Parent;
            }
            return AppContext.BaseDirectory;
        }

        // Брой класове от labels.json (масив или речник)
        private static int? TryCountLabelsFromJson(string path)
        {
            try
            {
                if (!File.Exists(path)) return null;
                using var doc = JsonDocument.Parse(File.ReadAllText(path));
                var root = doc.RootElement;

                if (root.ValueKind == JsonValueKind.Array) return root.GetArrayLength();

                if (root.ValueKind == JsonValueKind.Object)
                {
                    var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var p in root.EnumerateObject())
                        if (p.Value.ValueKind == JsonValueKind.String)
                        {
                            var s = p.Value.GetString();
                            if (!string.IsNullOrWhiteSpace(s)) set.Add(s!);
                        }
                    return set.Count;
                }
            }
            catch { }
            return null;
        }

        // Fallback: броим класове от data/splits/*.tsv (train -> images -> valid -> test)
        private static int? TryCountClassesFromSplits()
        {
            try
            {
                var root = GetSolutionRoot();
                var splits = Path.Combine(root, "data", "splits");
                if (!Directory.Exists(splits)) return null;

                string[] candidates = { "train.tsv", "images.tsv", "valid.tsv", "test.tsv" };
                string? file = candidates.Select(n => Path.Combine(splits, n)).FirstOrDefault(File.Exists);
                if (file is null) return null;

                var labels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                foreach (var line in File.ReadLines(file))
                {
                    var ln = line.Trim();
                    if (ln.Length == 0) continue;
                    if (ln.StartsWith("path", StringComparison.OrdinalIgnoreCase) ||
                        ln.StartsWith("image", StringComparison.OrdinalIgnoreCase)) continue;

                    var parts = ln.Split('\t');
                    if (parts.Length < 2) continue;
                    var label = parts[1].Trim();
                    if (label.Length > 0) labels.Add(label);
                }

                return labels.Count > 0 ? labels.Count : (int?)null;
            }
            catch { return null; }
        }

        // Четем Micro/Macro от metrics.json или metrics_summary.txt (0..1 или проценти)
        private (float? micro, float? macro) TryLoadTrainingMetrics()
        {
            try
            {
                float? micro = null, macro = null;

                // metrics.json (предпочитан)
                if (File.Exists(_metricsJson))
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(_metricsJson));
                    var root = doc.RootElement;

                    float? Fix(JsonElement e)
                    {
                        if (!e.TryGetDouble(out var d)) return null;
                        return (float)(d > 1.0001 ? d / 100.0 : d); // 93.75 => 0.9375
                    }

                    if (root.TryGetProperty("micro", out var mi)) micro = Fix(mi);
                    if (root.TryGetProperty("macro", out var ma)) macro = Fix(ma);
                }

                // metrics_summary.txt (fallback)
                if (!(micro.HasValue && macro.HasValue) && File.Exists(_metricsTxt))
                {
                    foreach (var line in File.ReadAllLines(_metricsTxt))
                    {
                        var parts = line.Split(':', 2);
                        if (parts.Length < 2) continue;
                        var key = parts[0].Trim();
                        var val = parts[1].Trim();

                        static float? Parse(string s)
                        {
                            if (s.EndsWith("%") && double.TryParse(s.TrimEnd('%'), out var d1)) return (float)(d1 / 100.0);
                            if (double.TryParse(s, out var d2)) return (float)(d2 > 1.0001 ? d2 / 100.0 : d2);
                            return null;
                        }

                        if (key.StartsWith("MicroAccuracy", StringComparison.OrdinalIgnoreCase)) micro ??= Parse(val);
                        if (key.StartsWith("MacroAccuracy", StringComparison.OrdinalIgnoreCase)) macro ??= Parse(val);
                    }
                }

                return (micro, macro);
            }
            catch { return (null, null); }
        }

        // Пресмятаме Micro/Macro върху batch с истина (под-папки)
        private static (float micro, float macro, int classes) ComputeMetrics(IEnumerable<BatchRow> rows)
        {
            string Norm(string? s) => (s ?? "").Replace(' ', '_').ToUpperInvariant();
            var labeled = rows.Where(r => r.TrueLabel is not null).ToList();
            int correct = labeled.Count(r => Norm(r.TrueLabel) == Norm(r.Pred));
            float micro = labeled.Count == 0 ? 0 : (float)correct / labeled.Count;

            var byClass = labeled.GroupBy(r => Norm(r.TrueLabel)).ToList();
            float macro = byClass.Count == 0 ? 0 : byClass.Select(g =>
            {
                int c = g.Count(x => Norm(x.TrueLabel) == Norm(x.Pred));
                return (float)c / g.Count();
            }).Average();

            return (micro, macro, byClass.Count);
        }

        // Малки reflection помощници за четене на свойства от резултата
        private static string? GetStr(object obj, string prop)
            => obj.GetType().GetProperty(prop, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase)?.GetValue(obj) as string;

        private static float? GetNum(object obj, string prop)
        {
            var pi = obj.GetType().GetProperty(prop, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
            if (pi is null) return null;
            var v = pi.GetValue(obj);
            return v is float f ? f : v is double d ? (float)d : v is decimal m ? (float)m : (float?)null;
        }

        private static IReadOnlyList<CurrencyRecognizer.LabelScore>? GetTop5(object result)
        {
            var pi = result.GetType().GetProperty("top5", BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase)
                     ?? result.GetType().GetProperty("Top5", BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
            return pi?.GetValue(result) as IReadOnlyList<CurrencyRecognizer.LabelScore>;
        }

        // EXIF ориентация: въртим коректно
        private static Bitmap LoadBitmapRespectingExif(string path)
        {
            using var original = (Bitmap)Image.FromFile(path);
            const int ExifOrientationId = 0x0112; // 274
            if (!original.PropertyIdList.Contains(ExifOrientationId)) return (Bitmap)original.Clone();

            try
            {
                var prop = original.GetPropertyItem(ExifOrientationId);
                var val = prop?.Value;
                ushort orientation = (val != null && val.Length >= 2) ? BitConverter.ToUInt16(val, 0) : (ushort)1;
                var bmp = (Bitmap)original.Clone();
                switch (orientation)
                {
                    case 2: bmp.RotateFlip(RotateFlipType.RotateNoneFlipX); break;
                    case 3: bmp.RotateFlip(RotateFlipType.Rotate180FlipNone); break;
                    case 4: bmp.RotateFlip(RotateFlipType.Rotate180FlipX); break;
                    case 5: bmp.RotateFlip(RotateFlipType.Rotate90FlipX); break;
                    case 6: bmp.RotateFlip(RotateFlipType.Rotate90FlipNone); break;
                    case 7: bmp.RotateFlip(RotateFlipType.Rotate270FlipX); break;
                    case 8: bmp.RotateFlip(RotateFlipType.Rotate270FlipNone); break;
                }
                return bmp;
            }
            catch { return (Bitmap)original.Clone(); }
        }

        // Нулираме Top-5
        private void ClearTop5()
        {
            for (int i = 0; i < 5; i++)
            {
                _top5Name[i].Text = string.Empty;
                _top5Bar[i].Percent = 0; _top5Bar[i].Invalidate();
                _top5Pct[i].Text = string.Empty;
                _top5Name[i].Font = _fontRegular; _top5Pct[i].Font = _fontRegular;
            }
        }

        // Обновяваме Top-5 от резултата
        private void UpdateTop5(IReadOnlyList<CurrencyRecognizer.LabelScore> items)
        {
            for (int i = 0; i < 5; i++)
            {
                if (i < items.Count)
                {
                    var it = items[i];
                    string name = GetStr(it, "label") ?? GetStr(it, "name") ?? GetStr(it, "Label") ?? "—";
                    float p = GetNum(it, "probability") ?? GetNum(it, "score") ?? GetNum(it, "conf") ?? 0f;

                    int pct = (int)Math.Round(p * 100);
                    _top5Name[i].Text = name.Replace('_', ' ');
                    _top5Bar[i].Percent = Math.Min(100, Math.Max(0, pct));
                    _top5Pct[i].Text = pct + "%";
                    _top5Name[i].Font = _fontBold; _top5Pct[i].Font = _fontBold;
                }
                else
                {
                    _top5Name[i].Text = ""; _top5Bar[i].Percent = 0; _top5Pct[i].Text = "";
                    _top5Name[i].Font = _fontRegular; _top5Pct[i].Font = _fontRegular;
                }
            }
        }

        // Създаване на Top-5 решетка и добавяне към контейнера top5Host
        private void BuildTop5Grid()
        {
            _top5Grid = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 3,
                RowCount = 5,
                Margin = new Padding(0)
            };

            _top5Grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 35));
            _top5Grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 55));
            _top5Grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 10));

            for (int i = 0; i < 5; i++)
            {
                _top5Grid.RowStyles.Add(new RowStyle(SizeType.Percent, 20));

                _top5Name[i] = new Label
                {
                    Dock = DockStyle.Fill,
                    AutoSize = true,
                    TextAlign = ContentAlignment.MiddleLeft,
                    Margin = new Padding(0, 2, 6, 2)
                };

                _top5Bar[i] = new FancyBar
                {
                    Dock = DockStyle.Fill,
                    Height = 18,
                    Margin = new Padding(0, 6, 6, 6)
                };

                _top5Pct[i] = new Label
                {
                    Dock = DockStyle.Fill,
                    AutoSize = true,
                    TextAlign = ContentAlignment.MiddleRight,
                    Margin = new Padding(0, 2, 0, 2)
                };

                _top5Grid.Controls.Add(_top5Name[i], 0, i);
                _top5Grid.Controls.Add(_top5Bar[i], 1, i);
                _top5Grid.Controls.Add(_top5Pct[i], 2, i);
            }

            top5Host.Controls.Clear();
            top5Host.Controls.Add(_top5Grid);
        }

        // Почистване на текущото състояние
        private void ClearCurrent()
        {
            try { pic.Image?.Dispose(); pic.Image = null; } catch { }
            lblPred.Text = ""; lblDrop.Visible = true; ClearTop5();
            gridBatch.Rows.Clear(); chkDetails.Checked = false;
            _lastBatch.Clear(); _lastBatchRoot = null;
            lblMetrics.Text = _startupMetricsLine;   // връщаме стартовите Micro/Macro
            SetStatus("Ready");
        }

        private void BtnClear_Click(object? s, EventArgs e) => ClearCurrent();

        // Стил на основния бутон
        private void StylePrimaryButton(Button b)
        {
            b.ForeColor = Color.White; b.FlatStyle = FlatStyle.Flat; b.FlatAppearance.BorderSize = 0; b.Cursor = Cursors.Hand;
            b.MouseEnter += (s, e) => { if (b.Enabled && btnOpen.Enabled) b.BackColor = _btnColorHover; };
            b.MouseLeave += (s, e) => { if (b.Enabled && btnOpen.Enabled) b.BackColor = _btnColorDefault; };
        }
        private void SetBusy(bool busy)
        {
            btnOpen.Enabled = !busy;
            btnOpen.Text = busy ? _btnTextBusy : _btnTextDefault;
            btnOpen.BackColor = busy ? _btnColorBusy : _btnColorDefault;
            btnOpen.Cursor = busy ? Cursors.AppStarting : Cursors.Hand;
        }

        private void SetStatus(string text) => statusLbl.Text = text;
    }

    // Семпъл „полиращ“ бар за Top-5
    public class FancyBar : Control
    {
        public int Percent { get; set; }
        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            var g = e.Graphics;
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            var r = ClientRectangle;
            using var bg = new SolidBrush(Color.FromArgb(235, 238, 242));
            using var fg = new SolidBrush(SystemColors.Highlight);
            int radius = 6;
            using var pathBg = Rounded(r, radius); g.FillPath(bg, pathBg);
            var w = (int)(r.Width * Percent / 100.0);
            if (w > 0)
            {
                var rr = new Rectangle(r.X, r.Y, w, r.Height);
                using var pathFg = Rounded(rr, radius);
                g.FillPath(fg, pathFg);
            }
        }
        private static System.Drawing.Drawing2D.GraphicsPath Rounded(Rectangle rc, int radius)
        {
            var p = new System.Drawing.Drawing2D.GraphicsPath(); int d = radius * 2;
            p.AddArc(rc.X, rc.Y, d, d, 180, 90);
            p.AddArc(rc.Right - d, rc.Y, d, d, 270, 90);
            p.AddArc(rc.Right - d, rc.Bottom - d, d, d, 0, 90);
            p.AddArc(rc.X, rc.Bottom - d, d, d, 90, 90);
            p.CloseFigure(); return p;
        }
    }
}
