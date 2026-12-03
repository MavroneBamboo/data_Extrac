namespace AcceptanceFormExtractor.Services;

public sealed record ExtractionProgress(int Percent, string Stage, int Current = 0, int Total = 0,
    bool IsIndeterminate = false);
