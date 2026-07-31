namespace SER_AI;

internal static class AiSettings
{
    public static AiService CreateService(string? model = null)
    {
        var configuration = SerAiConfiguration.Current;
        configuration.ValidateAiSettings();
        model ??= configuration.AiModel;

        return new AiService(configuration.AiApiKey.Trim(), configuration.AiEndpoint.Trim(), model.Trim());
    }

}
