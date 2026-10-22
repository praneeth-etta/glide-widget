namespace GlideWidget;

/// <summary>What a panel shows. The panel tells it when it opens and closes.</summary>
internal interface IPanelContent
{
    /// <summary>True if the content draws its own header and padding, so the panel adds neither.</summary>
    bool HasOwnHeader => false;

    void Configure(PanelSettings panel, Settings settings);

    /// <summary>The panel is gliding in: take focus and refresh.</summary>
    void Opened();

    /// <summary>The panel is gliding away: stop any background work.</summary>
    void Closed();

    /// <summary>Lets the content use Esc first (e.g. to clear a filter). True if it did.</summary>
    bool HandleEscape();
}
