using Microsoft.ML;
using Microsoft.ML.Data;
using System.Text.Json;

namespace CurrencyClassifier.Core
{
    public sealed class CurrencyRecognizer : IDisposable
    {
        private readonly MLContext _ml;
        private readonly ITransformer _model;
        private readonly PredictionEngine<ImageRow, ImagePrediction> _engine;
        private readonly string[] _labels;

        public string ModelPath { get; }
        public string LabelsPath { get; }

        public CurrencyRecognizer(string modelPath, string labelsPath)
        {
            ModelPath = modelPath ?? throw new ArgumentNullException(nameof(modelPath));
            LabelsPath = labelsPath ?? throw new ArgumentNullException(nameof(labelsPath));

            if (!File.Exists(ModelPath))
                throw new FileNotFoundException("Не е намерен моделът.", ModelPath);

            _ml = new MLContext(seed: 123);
            _model = _ml.Model.Load(ModelPath, out _);
            _engine = _ml.Model.CreatePredictionEngine<ImageRow, ImagePrediction>(_model);

            _labels = File.Exists(LabelsPath)
                ? (JsonSerializer.Deserialize<string[]>(File.ReadAllText(LabelsPath)) ?? Array.Empty<string>())
                : Array.Empty<string>();
        }

        /// <summary>
        /// Прави предсказване и връща етикета с най-висока вероятност + топ 5.
        /// </summary>
        public PredictionResult Predict(string imagePath)
        {
            if (string.IsNullOrWhiteSpace(imagePath) || !File.Exists(imagePath))
                throw new FileNotFoundException("Невалиден път до изображението.", imagePath);

            var pred = _engine.Predict(new ImageRow { ImagePath = imagePath });
            var scores = pred.Score ?? Array.Empty<float>();

            // топ 5
            var top = scores
                .Select((p, i) => new { i, p })
                .OrderByDescending(x => x.p)
                .Take(5)
                .Select(x => new LabelScore(
                    name: (_labels.Length == scores.Length && x.i < _labels.Length) ? _labels[x.i] : $"Class#{x.i}",
                    probability: x.p))
                .ToArray();

            // окончателен етикет
            var argmax = scores.Length > 0 ? Array.IndexOf(scores, scores.Max()) : -1;
            var bestName = (argmax >= 0 && _labels.Length == scores.Length && argmax < _labels.Length)
                ? _labels[argmax]
                : pred.PredictedLabel;

            return new PredictionResult(bestName, scores.Length > 0 ? scores.Max() : 0f, top);
        }

        public void Dispose()
        {
            (_engine as IDisposable)?.Dispose();
        }

        // DTO-та (поддържат формата от тренинга)
        private sealed class ImageRow
        {
            [LoadColumn(0)] public string ImagePath { get; set; } = string.Empty;
            [LoadColumn(1)] public string Label { get; set; } = string.Empty;
        }

        private sealed class ImagePrediction
        {
            [ColumnName("PredictedLabel")] public string PredictedLabel { get; set; } = string.Empty;
            public float[] Score { get; set; } = Array.Empty<float>();
        }

        public readonly record struct LabelScore(string name, float probability);
        public readonly record struct PredictionResult(string label, float probability, IReadOnlyList<LabelScore> top5);
    }
}
