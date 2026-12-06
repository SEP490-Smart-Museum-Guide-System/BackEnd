namespace SMGS.Infrastructure.Services;

public class GuideModelOptions
{
    public const string SectionName = "ArtifactGuide";
    public bool Enabled { get; set; }
    // The production chatbot runs on the Hugging Face Space. Local development
    // explicitly overrides this value in appsettings.Development.json.
    public string BaseUrl { get; set; } = "https://trungnam1644-smgs-ai-guide.hf.space/";
    public string ServiceKey { get; set; } = "";
    public int HistoryRetentionHours { get; set; } = 24;
}
