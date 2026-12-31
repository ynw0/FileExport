namespace FileExport.Server;

// Tesseract 的词级置信度是识别质量指标，不是文件是否安全的概率。
internal readonly record struct OcrQuality(int Tokens, int LowTokens, double Mean)
{
    internal bool Empty => Tokens == 0;
    internal double LowRatio => Empty ? 0 : (double)LowTokens / Tokens;
    // 初始工程阈值：少量低置信度词只提示；明显集中或整体偏低才判为质量不足。
    internal bool Severe(int minimum) => LowTokens >= 3 && (LowRatio >= 0.25 || Mean < minimum);
    internal bool NeedsRetry(int minimum) => Empty || Severe(minimum);

    internal static OcrQuality Assess(IEnumerable<double> scores, int minimum)
    {
        int tokens = 0, low = 0;
        double sum = 0;
        foreach (double score in scores)
        {
            if (!double.IsFinite(score) || score < 0 || score > 100)
                throw new InvalidDataException("OCR 词级置信度无效。");
            tokens++;
            if (score < minimum) low++;
            sum += score;
        }
        return new(tokens, low, tokens == 0 ? 0 : sum / tokens);
    }
}
