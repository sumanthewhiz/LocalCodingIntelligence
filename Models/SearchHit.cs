namespace LocalCodingIntelligence.Models;

/// <summary>
/// A ranked search hit returned by the trigram index.
/// </summary>
public class SearchHit
{
    public string FilePath { get; set; } = string.Empty;
    public int Line { get; set; }
    public string Snippet { get; set; } = string.Empty;
    public double Score { get; set; }
}
