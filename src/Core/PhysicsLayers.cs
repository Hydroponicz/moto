namespace Moto.Core;

/// <summary>Collision layer bits. Keep in sync with Project Settings &gt; Layer Names if you name them there.</summary>
public static class PhysicsLayers
{
    public const uint Terrain = 1 << 0;   // layer 1
    public const uint Vehicles = 1 << 1;  // layer 2
    public const uint Props = 1 << 2;     // layer 3 (gates, tuff blocks, banners)
    public const uint Riders = 1 << 3;    // layer 4 (NPC riders, ragdolls)

    /// <summary>What wheels and suspension rays hit.</summary>
    public const uint Drivable = Terrain | Props;
}
