using System.Collections;
using System.Drawing;
using Rhino.Display;
using Rhino.Geometry;

namespace rhDock.Rhino;

/// <summary>
/// The one table of values the host Previews and Bakes. RhinoCommon value types that stand for geometry become geometry here,
/// so Preview, Bake and the Preview Style family agree on what is drawable, and Item Colors are resolved in one place.
/// </summary>
internal static class OutputGeometry
{
    /// <summary>The suffix of an output that carries Item Colors for the output named without it.</summary>
    public const string ColorsSuffix = "Colors";

    /// <summary>Whether a leaf stands for geometry the host can draw.</summary>
    public static bool IsDrawable(object leaf) => leaf is GeometryBase or Point3d or Line or Polyline or Arc or Circle or Rectangle3d or Box or BoundingBox
        || HasMeshConversion(leaf);

    /// <summary>A host-owned copy to draw or Bake: a GeometryBase, or a Point3d. Null when the leaf is not drawable or not valid.</summary>
    public static object? Copy(object leaf) => leaf switch
    {
        Mesh mesh => mesh.DuplicateMesh(),
        Surface surface => surface.ToBrep(),
        global::Rhino.Geometry.Point point => point.Location,
        GeometryBase geometry => geometry.Duplicate(),
        Point3d point => point,
        Line line => new LineCurve(line),
        Polyline polyline => new PolylineCurve(polyline),
        Arc arc when arc.IsValid => new ArcCurve(arc),
        Circle circle when circle.IsValid => new ArcCurve(circle),
        Rectangle3d rectangle when rectangle.IsValid => new PolylineCurve(rectangle.ToPolyline()),
        Box box when box.IsValid => box.ToBrep(),
        BoundingBox box when box.IsValid => box.ToBrep(),
        _ => HasMeshConversion(leaf) && leaf.GetType().GetMethod("toRhinoMesh", Type.EmptyTypes)!.Invoke(leaf, null) is Mesh converted
            ? converted.DuplicateMesh() : null
    };

    /// <summary>
    /// The leaves of a value with the index of the top-level item each came from. Every list item counts, null included,
    /// so Item Colors stay aligned when one item fails; the leaves of a nested list share their branch's index. A single value is item 0.
    /// </summary>
    public static IEnumerable<(object Leaf, int Item)> Items(object? value)
    {
        if (!IsSequence(value))
        {
            foreach (var leaf in Leaves(value)) yield return (leaf, 0);
            yield break;
        }
        var index = 0;
        foreach (var item in (IEnumerable)value!)
        {
            foreach (var leaf in Leaves(item)) yield return (leaf, index);
            index++;
        }
    }

    /// <summary>A value's leaves in order. A Polyline is a list of points too, so it is matched as one geometry before lists are walked.</summary>
    public static IEnumerable<object> Leaves(object? value)
    {
        if (value is null) yield break;
        if (IsSequence(value))
        {
            foreach (var item in (IEnumerable)value)
                foreach (var leaf in Leaves(item)) yield return leaf;
        }
        else yield return value;
    }

    /// <summary>
    /// Item Colors for an output: the colors of the output named "&lt;name&gt;Colors" beside it, by top-level item,
    /// with null where an entry is not a color. Null when there is no such output.
    /// </summary>
    public static Color?[]? ItemColors(IReadOnlyDictionary<string, object?> outputs, string name)
    {
        if (!outputs.TryGetValue(name + ColorsSuffix, out var value) || value is null) return null;
        return IsSequence(value) ? ((IEnumerable)value).Cast<object?>().Select(AsColor).ToArray() : [AsColor(value)];
    }

    private static Color? AsColor(object? value) => value switch
    {
        Color color => color,
        Color4f color => color.AsSystemColor(),
        _ => null
    };

    private static bool IsSequence(object? value) => value is IEnumerable && value is not string && value is not GeometryBase && value is not Polyline;

    private static bool HasMeshConversion(object leaf) => leaf.GetType().GetMethod("toRhinoMesh", Type.EmptyTypes)?.ReturnType == typeof(Mesh);
}
