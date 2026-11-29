using Unreal.Core.Attributes;
using Unreal.Core.Contracts;
using Unreal.Core.Models;
using Unreal.Core.Models.Enums;

namespace FortniteReplayReader.Models.NetFieldExports.Vehicles;

/// <summary>
/// Treasure Hunters Companion patch: any drivable vehicle (cars, boats...), aliased here through
/// <see cref="Unreal.Core.NetFieldParser.AliasResolver"/>, so we can follow where it drives.
/// </summary>
[NetFieldExportGroup(GenericVehicle.GroupPath, minimalParseMode: ParseMode.Minimal)]
public class GenericVehicle : INetFieldExportGroup
{
    public const string GroupPath = "__THC.GenericVehicle";

    [NetFieldExport("ReplicatedMovement", RepLayoutCmdType.RepMovement)]
    [RepMovement(
        locationQuantizationLevel: VectorQuantization.RoundWholeNumber,
        rotationQuantizationLevel: RotatorQuantization.ShortComponents,
        velocityQuantizationLevel: VectorQuantization.RoundTwoDecimals)]
    public FRepMovement? ReplicatedMovement { get; set; }
}
