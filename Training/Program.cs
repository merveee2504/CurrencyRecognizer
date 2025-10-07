using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Collections.Generic;
using Microsoft.ML;
using Microsoft.ML.Data;
using Microsoft.ML.Vision;

namespace Training;

public class ImageRow
{
    [LoadColumn(0)] public string ImagePath { get; set; } = string.Empty; // относителен път спрямо data\raw
    [LoadColumn(1)] public string Label { get; set; } = string.Empty;     // име на папката (BGN_5, EUR_10, ...)
}

public class ImagePrediction
{
    [ColumnName("PredictedLabel")] public string PredictedLabel { get; set; } = string.Empty;
    public float[] Score { get; set; } = Array.Empty<float>();
}

internal class Program
{
    static void Main(string[] args)
    {
        // 0) Намираме ...\data\raw (по-нагоре от bin\)
        var rawDir = FindDataRoot(); // това е ...\data\raw
        var solutionRoot = Directory.GetParent(Path.GetDirectoryName(rawDir)!)!.FullName;

        // папка за TSV сплитовете -> ...\data\splits
        var dataRoot = Directory.GetParent(rawDir)!.FullName; // ...\data
        var splitsDir = Path.Combine(dataRoot, "splits");
        Directory.CreateDirectory(splitsDir);

        var modelsDir = Path.Combine(solutionRoot, "models");
        Directory.CreateDirectory(modelsDir);

        Console.WriteLine($"RAW DIR   : {rawDir}");
        Console.WriteLine($"SPLITS DIR: {splitsDir}");

        // Папките (класове) – СОРТИРАНО: валута → номинал
        var classDirs = GetSortedClassDirs(rawDir).Select(d => d.Name).ToArray();
        Console.WriteLine("CLASS FOLDERS: " + (classDirs.Length == 0 ? "(none)" : string.Join(", ", classDirs)));

        // TSV файлове в data\splits
        var tsvAll = Path.Combine(splitsDir, "images.tsv");
        var tsvTrain = Path.Combine(splitsDir, "train.tsv");
        var tsvValid = Path.Combine(splitsDir, "valid.tsv");   // NEW
        var tsvTest = Path.Combine(splitsDir, "test.tsv");

        var modelPath = Path.Combine(modelsDir, "model.zip");
        var labelsPath = Path.Combine(modelsDir, "labels.json");
        var cmCsvPath = Path.Combine(modelsDir, "metrics_confusion_matrix.csv");
        var summaryPath = Path.Combine(modelsDir, "metrics_summary.txt");

        // 1) TSV + стратифициране (чете от rawDir, пише в splitsDir)
        Console.WriteLine("=> Generating TSV files from folders in data\\raw ...");
        var allStats = WriteTsvFromFolders(rawDir, tsvAll);
        PrintStats("ALL", allStats);

        // първо train/test
        var splitStats = BuildTsvStratified(rawDir, tsvTrain, tsvTest, testFraction: 0.20, seed: 7);
        PrintStats("TRAIN", splitStats.TrainPerClass);
        PrintStats("TEST", splitStats.TestPerClass);
        PrintHead(tsvTrain, "train.tsv");
        PrintHead(tsvTest, "test.tsv");

        // 1.1) отделяме VALID от TRAIN (15% по класове)
        if (!File.Exists(tsvValid))
        {
            Console.WriteLine("=> Creating valid.tsv (15% of train, stratified) ...");
            SplitTrainIntoTrainValid(tsvTrain, tsvValid, validFraction: 0.15, seed: 7);
        }
        PrintHead(tsvValid, "valid.tsv");

        // 2) Данни – зареждаме TSV; изображенията се търсят в rawDir
        var ml = new MLContext(seed: 7);
        var trainRaw = ml.Data.LoadFromTextFile<ImageRow>(tsvTrain, hasHeader: false, separatorChar: '\t');
        var validRaw = ml.Data.LoadFromTextFile<ImageRow>(tsvValid, hasHeader: false, separatorChar: '\t');
        var testRaw = ml.Data.LoadFromTextFile<ImageRow>(tsvTest, hasHeader: false, separatorChar: '\t');

        // гаранция за >= 2 класа
        var trainLabelsStr = ml.Data.CreateEnumerable<ImageRow>(trainRaw, false)
                                    .Select(r => r.Label).Distinct().ToList();
        if (trainLabelsStr.Count < 2)
            throw new InvalidOperationException("Train има по-малко от 2 класа. Провери STATS/HEAD и структурата на data\\raw.");

        // 3) PREPROC (учи се върху train и се прилага върху valid/test)
        var preproc = ml.Transforms.LoadRawImageBytes(
                            outputColumnName: "Image",
                            imageFolder: rawDir, // <- важно: търси файловете в data\raw
                            inputColumnName: nameof(ImageRow.ImagePath))
                      .Append(ml.Transforms.Conversion.MapValueToKey(
                            outputColumnName: "LabelAsKey",
                            inputColumnName: nameof(ImageRow.Label)));

        var preprocModel = preproc.Fit(trainRaw);
        var train = preprocModel.Transform(trainRaw);
        var valid = preprocModel.Transform(validRaw);

        // 4) Треньор
        var trainer = ml.MulticlassClassification.Trainers.ImageClassification(
            new ImageClassificationTrainer.Options
            {
                FeatureColumnName = "Image",
                LabelColumnName = "LabelAsKey",
                BatchSize = 8,
                Epoch = 15,
                LearningRate = 0.0005f,
                ValidationSet = valid 
            });

        // Пълен pipeline: пазим key версия + string версия за удобство
        var fullPipeline = preproc
            .Append(trainer)
            .Append(ml.Transforms.CopyColumns("PredictedLabelKey", "PredictedLabel"))
            .Append(ml.Transforms.Conversion.MapKeyToValue(
                outputColumnName: "PredictedLabel",
                inputColumnName: "PredictedLabelKey"));

        Console.WriteLine("=> Training...");
        var model = fullPipeline.Fit(trainRaw); // Fit върху RAW train (pipeline съдържа preproc)
        Console.WriteLine("=> Done training.");

        // 5) Оценка върху RAW test (pipeline ще приложи preproc вътрешно)
        var scored = model.Transform(testRaw);
        var metrics = ml.MulticlassClassification.Evaluate(
            scored,
            labelColumnName: "LabelAsKey",
            predictedLabelColumnName: "PredictedLabelKey");

        Console.WriteLine($"MicroAccuracy: {metrics.MicroAccuracy:P2}");
        Console.WriteLine($"MacroAccuracy: {metrics.MacroAccuracy:P2}");
        Console.WriteLine($"LogLoss: {metrics.LogLoss:F4}");

        // 6) Запис на модела
        ml.Model.Save(model, trainRaw.Schema, modelPath);
        Console.WriteLine($"=> Saved model: {modelPath}");

        // 7) Етикети – от KeyValues на LabelAsKey
        var labels = GetKeyValuesAsStrings(scored.Schema, "LabelAsKey")
                     ?? trainLabelsStr.OrderBy(x => x).ToArray();
        File.WriteAllText(labelsPath, JsonSerializer.Serialize(labels, new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine($"=> Saved label map: {labelsPath}");

        // 8) Матрица на объркванията
        WriteConfusionMatrixCsv(metrics.ConfusionMatrix, labels, cmCsvPath);
        Console.WriteLine($"=> Saved confusion matrix CSV: {cmCsvPath}");

        // 9) Кратко резюме за документация
        File.WriteAllLines(summaryPath, new[]
        {
            $"MicroAccuracy: {metrics.MicroAccuracy:P2}",
            $"MacroAccuracy: {metrics.MacroAccuracy:P2}",
            $"LogLoss: {metrics.LogLoss:F4}",
            $"Date: {DateTime.Now:yyyy-MM-dd HH:mm}"
        });
        Console.WriteLine($"=> Saved metrics summary: {summaryPath}");

        Console.WriteLine("All done. Press Enter to exit.");
        Console.ReadLine();
    }

    // ───────────────────────── Подреждане по валута/номинал ─────────────────────────

    static IEnumerable<DirectoryInfo> GetSortedClassDirs(string dataRoot)
    {
        if (!Directory.Exists(dataRoot)) return Array.Empty<DirectoryInfo>();
        return new DirectoryInfo(dataRoot)
            .EnumerateDirectories()
            .OrderBy(d => ParseLabel(d.Name).Cur)
            .ThenBy(d => ParseLabel(d.Name).Val);
    }

    static (string Cur, int Val) ParseLabel(string label)
    {
        var p = label.Split('_');
        var cur = p.Length > 0 ? p[0] : label;
        int val = int.MaxValue;
        if (p.Length > 1 && int.TryParse(p[1], out var v)) val = v;
        return (cur, val);
    }

    static IEnumerable<KeyValuePair<string, int>> OrderPerClass(Dictionary<string, int> perClass) =>
        perClass.OrderBy(k => ParseLabel(k.Key).Cur)
                .ThenBy(k => ParseLabel(k.Key).Val);

    // ───────────────────────── Помощни методи ─────────────────────────

    static string FindDataRoot()
    {
        var baseDir = AppContext.BaseDirectory; // ...\Training\bin\Debug\net8.0\[rid]\
        var dir = new DirectoryInfo(baseDir);

        string? best = null; int bestScore = -1;
        for (int i = 0; i < 8 && dir != null; i++, dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "data", "raw");
            if (Directory.Exists(candidate))
            {
                int classes = 0;
                try { classes = Directory.EnumerateDirectories(candidate).Count(); } catch { /* ignore */ }
                if (classes <= 1) continue;
                if (classes > bestScore) { bestScore = classes; best = candidate; }
            }
        }
        return best ?? Path.Combine(baseDir, "..", "..", "..", "..", "..", "data", "raw");
    }

    static Dictionary<string, int> WriteTsvFromFolders(string dataRoot, string outTsv)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(outTsv)!);
        var exts = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".jpg", ".jpeg", ".png", ".bmp" };

        var sb = new StringBuilder();
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);

        foreach (var dir in GetSortedClassDirs(dataRoot))
        {
            string label = dir.Name;
            var files = Directory.EnumerateFiles(dir.FullName, "*.*", SearchOption.AllDirectories)
                                 .Where(p => exts.Contains(Path.GetExtension(p))).ToList();

            Console.WriteLine($"  [{label}] files found: {files.Count}");
            foreach (var file in files)
            {
                var rel = Path.GetRelativePath(dataRoot, file).Replace('/', '\\');
                sb.Append(rel).Append('\t').Append(label).AppendLine();
            }
            if (files.Count > 0) counts[label] = files.Count;
        }

        File.WriteAllText(outTsv, sb.ToString(), Encoding.UTF8);
        return counts;
    }

    // train/test стратифициране
    static (Dictionary<string, int> TrainPerClass, Dictionary<string, int> TestPerClass)
        BuildTsvStratified(string dataRoot, string outTrainTsv, string outTestTsv, double testFraction, int seed)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(outTrainTsv)!);
        Directory.CreateDirectory(Path.GetDirectoryName(outTestTsv)!);

        var rnd = new Random(seed);
        var exts = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".jpg", ".jpeg", ".png", ".bmp" };

        var train = new List<(string rel, string label)>();
        var test = new List<(string rel, string label)>();
        var trainCount = new Dictionary<string, int>(StringComparer.Ordinal);
        var testCount = new Dictionary<string, int>(StringComparer.Ordinal);

        foreach (var dir in GetSortedClassDirs(dataRoot))
        {
            string label = dir.Name;
            var files = Directory.EnumerateFiles(dir.FullName, "*.*", SearchOption.AllDirectories)
                                 .Where(p => exts.Contains(Path.GetExtension(p)))
                                 .OrderBy(_ => rnd.Next())
                                 .ToList();
            if (files.Count == 0) continue;

            int nTest = (int)Math.Round(files.Count * testFraction);
            nTest = Math.Clamp(nTest, 0, files.Count - 1);

            var testFiles = files.Take(nTest);
            var trainFiles = files.Skip(nTest);

            foreach (var f in trainFiles)
            {
                var rel = Path.GetRelativePath(dataRoot, f).Replace('/', '\\');
                train.Add((rel, label));
                trainCount[label] = trainCount.GetValueOrDefault(label) + 1;
            }
            foreach (var f in testFiles)
            {
                var rel = Path.GetRelativePath(dataRoot, f).Replace('/', '\\');
                test.Add((rel, label));
                testCount[label] = testCount.GetValueOrDefault(label) + 1;
            }
        }

        File.WriteAllLines(outTrainTsv, train.Select(t => $"{t.rel}\t{t.label}"), Encoding.UTF8);
        File.WriteAllLines(outTestTsv, test.Select(t => $"{t.rel}\t{t.label}"), Encoding.UTF8);

        return (trainCount, testCount);
    }

    // НОВО: отделя 15% от train.tsv за valid.tsv (стратифицирано)
    static void SplitTrainIntoTrainValid(string trainTsv, string validTsv, double validFraction, int seed)
    {
        var rnd = new Random(seed);
        var byLabel = File.ReadAllLines(trainTsv)
            .Select(l => l.Split('\t'))
            .Where(p => p.Length >= 2)
            .GroupBy(p => p[1])
            .ToDictionary(g => g.Key, g => g.Select(p => p[0]).ToList());

        var newTrain = new List<string>();
        var newValid = new List<string>();

        foreach (var kv in byLabel)
        {
            var imgs = kv.Value.OrderBy(_ => rnd.Next()).ToList();
            int k = Math.Max(1, (int)Math.Round(imgs.Count * validFraction));
            newValid.AddRange(imgs.Take(k).Select(p => $"{p}\t{kv.Key}"));
            newTrain.AddRange(imgs.Skip(k).Select(p => $"{p}\t{kv.Key}"));
        }

        File.WriteAllLines(trainTsv, newTrain, Encoding.UTF8);
        File.WriteAllLines(validTsv, newValid, Encoding.UTF8);
    }

    static void PrintStats(string title, Dictionary<string, int> perClass)
    {
        Console.WriteLine($"-- {title} STATS --");
        if (perClass.Count == 0) { Console.WriteLine("  (no images found)"); return; }
        int total = perClass.Values.Sum();
        Console.WriteLine($"  Classes: {perClass.Count}, Images: {total}");
        foreach (var kv in OrderPerClass(perClass))
            Console.WriteLine($"  {kv.Key}: {kv.Value}");
    }

    static void PrintHead(string path, string name, int n = 10)
    {
        Console.WriteLine($"-- HEAD {name} --");
        if (!File.Exists(path)) { Console.WriteLine("  (missing)"); return; }
        foreach (var line in File.ReadLines(path).Take(n))
            Console.WriteLine("  " + line);
    }

    static string[]? GetKeyValuesAsStrings(DataViewSchema schema, string keyColumnName)
    {
        if (!TryGetColumnIndex(schema, keyColumnName, out var idx)) return null;
        var col = schema[idx];
        if (TryGetColumnIndex(col.Annotations.Schema, "KeyValues", out _))
        {
            VBuffer<ReadOnlyMemory<char>> keyVals = default;
            col.Annotations.GetValue("KeyValues", ref keyVals);
            return keyVals.DenseValues().Select(s => s.ToString()).ToArray();
        }
        return null;
    }

    static bool TryGetColumnIndex(DataViewSchema schema, string name, out int index)
    {
        for (int i = 0; i < schema.Count; i++)
        {
            if (schema[i].Name.Equals(name, StringComparison.Ordinal))
            { index = i; return true; }
        }
        index = -1; return false;
    }

    static void WriteConfusionMatrixCsv(ConfusionMatrix cm, IReadOnlyList<string> labels, string outCsv)
    {
        var counts = cm.Counts; var n = counts.Count;
        using var sw = new StreamWriter(outCsv, false, Encoding.UTF8);
        sw.Write("Actual/Predicted");
        for (int j = 0; j < n; j++) sw.Write($",{labels[j]}");
        sw.WriteLine();
        for (int i = 0; i < n; i++)
        {
            sw.Write(labels[i]);
            for (int j = 0; j < n; j++) sw.Write($",{counts[i][j]}");
            sw.WriteLine();
        }
    }
}
