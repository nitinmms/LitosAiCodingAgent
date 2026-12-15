using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace Litos.VoiceDrive.Core.WakeWord;

/// <summary>
/// openWakeWord's streaming pipeline (https://github.com/dscripka/openWakeWord, utils.AudioFeatures + Model.predict),
/// ported to C#. Feed 16 kHz mono 16-bit audio in 80 ms chunks (1280 samples); each chunk returns the wake word's score
/// (0–1). Three ONNX models: melspectrogram → speech embedding (Google's speech_embedding) → the wake word classifier.
/// No Android code here, so it can be checked on a PC against the Python original.
/// </summary>
public sealed class WakeWordDetector : IDisposable
{
    public const int SampleRate = 16000;
    public const int ChunkSamples = 1280;          // 80 ms
    const int MelContextSamples = 160 * 3;         // extra history openWakeWord feeds the mel model
    const int MelBins = 32;
    const int EmbeddingWindow = 76;                // mel frames per embedding
    const int MelFramesPerChunk = 8;
    const int MelBufferMax = 10 * 97;
    const int FeatureBufferMax = 120;
    const int WarmUpPredictions = 5;               // openWakeWord zeroes the first 5 predictions

    readonly InferenceSession _mel, _embedding, _wake;
    readonly string _melInput, _embeddingInput, _wakeInput;
    readonly int _wakeFrames;                      // embeddings the classifier looks at (16 for the stock models)
    readonly short[] _raw = new short[ChunkSamples + MelContextSamples];
    int _rawCount;
    readonly List<float[]> _melBuffer = new();
    readonly List<float[]> _features = new();
    int _predictions;

    public WakeWordDetector(byte[] melspectrogramModel, byte[] embeddingModel, byte[] wakeWordModel, int? seed = null)
    {
        var options = new SessionOptions { IntraOpNumThreads = 1, InterOpNumThreads = 1 };
        _mel = new InferenceSession(melspectrogramModel, options);
        _embedding = new InferenceSession(embeddingModel, options);
        _wake = new InferenceSession(wakeWordModel, options);
        _melInput = _mel.InputMetadata.Keys.First();
        _embeddingInput = _embedding.InputMetadata.Keys.First();
        _wakeInput = _wake.InputMetadata.Keys.First();
        _wakeFrames = _wake.InputMetadata[_wakeInput].Dimensions[1];
        Reset(seed);
    }

    /// <summary>Clear history, as at start-up: mel buffer of ones, feature buffer from 4 s of quiet random noise.</summary>
    public void Reset(int? seed = null)
    {
        _rawCount = 0;
        _predictions = 0;
        _melBuffer.Clear();
        for (var i = 0; i < EmbeddingWindow; i++) _melBuffer.Add(Enumerable.Repeat(1f, MelBins).ToArray());

        var random = seed is null ? new Random() : new Random(seed.Value);
        var noise = new short[SampleRate * 4];
        for (var i = 0; i < noise.Length; i++) noise[i] = (short)random.Next(-1000, 1000);
        var mel = Melspectrogram(noise);
        _features.Clear();
        for (var start = 0; start + EmbeddingWindow <= mel.Count; start += MelFramesPerChunk)
            _features.Add(Embed(mel, start));
    }

    /// <summary>Process one 80 ms chunk; returns the wake word score for it.</summary>
    public float Process(ReadOnlySpan<short> chunk)
    {
        if (chunk.Length != ChunkSamples) throw new ArgumentException($"Chunks must be {ChunkSamples} samples.");

        // Keep the last chunk plus 3 hops of history for the mel model (fewer at the very start, like the original).
        var keep = Math.Min(_rawCount, MelContextSamples);
        Array.Copy(_raw, _rawCount - keep, _raw, 0, keep);
        chunk.CopyTo(_raw.AsSpan(keep));
        _rawCount = keep + ChunkSamples;

        _melBuffer.AddRange(Melspectrogram(_raw.AsSpan(0, _rawCount)));
        if (_melBuffer.Count > MelBufferMax) _melBuffer.RemoveRange(0, _melBuffer.Count - MelBufferMax);

        _features.Add(Embed(_melBuffer, _melBuffer.Count - EmbeddingWindow));
        if (_features.Count > FeatureBufferMax) _features.RemoveRange(0, _features.Count - FeatureBufferMax);

        var input = new DenseTensor<float>(new[] { 1, _wakeFrames, 96 });
        for (var f = 0; f < _wakeFrames; f++)
        {
            var feature = _features[_features.Count - _wakeFrames + f];
            for (var d = 0; d < 96; d++) input[0, f, d] = feature[d];
        }
        using var results = _wake.Run(new[] { NamedOnnxValue.CreateFromTensor(_wakeInput, input) });
        var score = results.First().AsEnumerable<float>().First();
        return _predictions++ < WarmUpPredictions ? 0f : score;
    }

    List<float[]> Melspectrogram(ReadOnlySpan<short> samples)
    {
        var input = new DenseTensor<float>(new[] { 1, samples.Length });
        for (var i = 0; i < samples.Length; i++) input[0, i] = samples[i];
        using var results = _mel.Run(new[] { NamedOnnxValue.CreateFromTensor(_melInput, input) });
        var values = results.First().AsEnumerable<float>().ToArray();   // [time, 1, frames, 32] → frames × 32
        var frames = new List<float[]>(values.Length / MelBins);
        for (var f = 0; f < values.Length / MelBins; f++)
        {
            var frame = new float[MelBins];
            for (var b = 0; b < MelBins; b++) frame[b] = values[f * MelBins + b] / 10f + 2f;
            frames.Add(frame);
        }
        return frames;
    }

    float[] Embed(List<float[]> mel, int start)
    {
        var input = new DenseTensor<float>(new[] { 1, EmbeddingWindow, MelBins, 1 });
        for (var f = 0; f < EmbeddingWindow; f++)
            for (var b = 0; b < MelBins; b++) input[0, f, b, 0] = mel[start + f][b];
        using var results = _embedding.Run(new[] { NamedOnnxValue.CreateFromTensor(_embeddingInput, input) });
        return results.First().AsEnumerable<float>().ToArray();
    }

    public void Dispose()
    {
        _mel.Dispose();
        _embedding.Dispose();
        _wake.Dispose();
    }
}
