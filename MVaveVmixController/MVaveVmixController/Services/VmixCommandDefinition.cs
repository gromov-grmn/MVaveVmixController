namespace MVaveVmixController.Services
{
    /// <summary>
    /// Описание команды для будущего каталога и редактора назначений.
    /// </summary>
    public sealed record VmixCommandDefinition(
        string Id,
        string Title,
        string Function,
        bool RequiresInput,
        bool SupportsDuration,
        string Category);
}
