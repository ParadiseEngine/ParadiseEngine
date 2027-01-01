using System.Runtime.InteropServices;

namespace Paradise.Rendering.Pbr;

/// <summary>The scene lights a frame shades, chosen once a frame: those that can add light
/// (<see cref="PbrLight.AddsLight"/>), in scene order, up to <see cref="PbrRenderer.LightBudget"/>.</summary>
/// <remarks>Every feature takes its lights from here, so a light left out costs none of them anything and a light's slot
/// means the same to all of them. A slot is a place among these lights and moves when a light before it goes dark; what
/// outlives a frame (shadow tiles, size memory) goes by the light's place in <see cref="PbrScene.Lights"/>,
/// <see cref="SceneIndex"/>, which does not.</remarks>
internal sealed class FrameLights
{
    private readonly List<PbrLight> _lights = [];
    private readonly List<int> _sceneIndices = [];
    private readonly List<int> _darkCasters = [];

    public int Count => _lights.Count;

    /// <summary>The light in a slot.</summary>
    public PbrLight this[int slot] => _lights[slot];

    /// <summary>The lights, by slot.</summary>
    public IReadOnlyList<PbrLight> Lights => _lights;

    /// <summary>Lights that can add light and were left out, past the budget.</summary>
    public int Dropped { get; private set; }

    /// <summary>The scene's first directional light where that one is dark, otherwise null. It lights nothing, but the
    /// sky's reflection still shows its sun in that light's direction.</summary>
    public PbrLight? DarkSun { get; private set; }

    /// <summary>The places in <see cref="PbrScene.Lights"/> of the shadow-casting lights left out because they are dark.</summary>
    public ReadOnlySpan<int> DarkCasters => CollectionsMarshal.AsSpan(_darkCasters);

    /// <summary>The place in <see cref="PbrScene.Lights"/> of the light in a slot.</summary>
    public int SceneIndex(int slot) => _sceneIndices[slot];

    public void Clear()
    {
        _lights.Clear();
        _sceneIndices.Clear();
        _darkCasters.Clear();
        Dropped = 0;
        DarkSun = null;
    }

    public void Select(List<PbrLight> scene, int budget)
    {
        Clear();
        var directional = false;
        for (var i = 0; i < scene.Count; i++)
        {
            var light = scene[i];
            var adds = light.AddsLight;
            if (_lights.Count == budget)
            {
                if (adds) Dropped++;
                continue;
            }
            if (light.Type == PbrLightType.Directional && !directional)
            {
                directional = true;
                if (!adds) DarkSun = light;
            }
            if (adds)
            {
                _lights.Add(light);
                _sceneIndices.Add(i);
            }
            else if (light.CastsShadows)
            {
                _darkCasters.Add(i);
            }
        }
    }
}
