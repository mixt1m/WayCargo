using System.Collections.Immutable;

using WayCargo.Cargo.Contracts.V1;

namespace WayCargo.Packing.Contracts.V1;

// The order of pieces within one stop is ours to choose: large pieces go in first and the last one
// loaded comes out first. Unloading in the loading order would leave every lane with a single piece.
public static class LoadingOrder
{
    public static IEnumerable<Move> AtStop(Guid stopId, Guid cargoId, LoadOperation operation, ImmutableArray<Piece> pieces)
    {
        var loading = pieces.OrderByDescending(piece => piece.VolumeM3).ThenByDescending(piece => piece.MassKg)
            .ThenBy(piece => piece.Id).Select(piece => new Move(stopId, cargoId, piece.Id, operation));
        return operation == LoadOperation.Pickup ? loading : loading.Reverse();
    }
}
