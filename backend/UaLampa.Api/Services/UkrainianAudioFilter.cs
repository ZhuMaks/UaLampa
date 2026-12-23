using UaLampa.Api.Models;

namespace UaLampa.Api.Services;

/// <summary>Залишає лише варіанти з українською озвучкою.</summary>
public class UkrainianAudioFilter
{
    public IEnumerable<StreamResult> Apply(IEnumerable<StreamResult> results)
    {
        // TODO: фільтрувати за AudioName
        return results;
    }
}
