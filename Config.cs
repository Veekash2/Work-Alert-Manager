namespace PipelineWatch;

static class Config
{
    // =====================================================================
    //  HARDCODE YOUR GITLAB TOKEN HERE, then rebuild (see README.md).
    //  A Personal Access Token with the "read_api" scope is enough.
    //  If left empty, the app asks for the token once and stores it in
    //  %APPDATA%\PipelineWatch\settings.json instead.
    // =====================================================================
    public const string GitLabToken = "";

    // Defaults for first launch; you can change them in the app.
    public const string DefaultHost = "https://gitlab.com";
    public const string DefaultProjectPath = "";   // each person sets their own GitLab project in Settings
    public const string DefaultBranch = "main";
}
