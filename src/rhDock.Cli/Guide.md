# rhDock guide for agents

rhDock runs one active C# Script at a time inside Rhino 8. A Script lives in a Working Repository (a folder with one `.csproj`). Its `Run(...)` parameters are Ports: the inputs and outputs shown in the rhDock panel. rhDock compiles the repository with Roslyn, runs the Script, draws its geometry outputs as a Preview, and adds them to the document only on Bake.

This guide is served by the `rhdock` MCP server: the `rhdock_guide` tool, the `rhdock://guide` resource, and `rhdock guide` on the command line all return it.

## Connect

- `rhdock_state` is the starting point: Rhino PID, open repository, selected Script, Ports, values, status, diagnostics and outputs.
- With no Rhino running, the first tool call starts Rhino 8 and waits for it. `rhdock_instances` lists running Rhinos, switches to another (`pid`), or starts a new one (`launch: true`).
- When `rhdock_state` shows no repository, call `rhdock_open_repository` with the repository folder, then `rhdock_scripts` and `rhdock_select_script` with a repository-relative path such as `Components/MyComponent.cs`.
- `get_context` describes the Rhino document: selection, active view, object and layer counts.

## Work loop

1. Read `rhdock_state`.
2. Edit the Script's source files. Saving a file reloads the repository on its own; `rhdock_reload` forces it and reports compile errors.
3. Set inputs with `rhdock_set_input` (numbers, text, booleans, colors, lists, enum names) and `rhdock_set_picks` (Rhino object GUIDs). `rhdock_request_pick` asks the user to pick in Rhino.
4. `rhdock_run` runs the Script once and returns its real status and diagnostics. A build that compiles is not a working Script.
5. Read `rhdock_outputs`, then look with `get_viewport_image`. Report what you saw, not what you expect.
6. `rhdock_bake` adds outputs to the document as one undoable step.

`revision` arguments are optional; pass one only when you want the call refused if the Script changed since you read it. When a tool reports that Rhino is waiting for input in a command, `cancel_command` sends Escape. Check RhinoCommon members with `rhdock_rhino_type` before using an API you are unsure of.

## Script contract

- A Script is a public class in `Components/` with one public instance method `Run(...)`. Optional `public const string` fields: `Name` (panel label), `Category` (grouping and order) and `Description`.
- Plain parameters are inputs. `ref` and `out` parameters are outputs. A default value makes an input optional; put optional parameters last.
- Lists and arrays are passed whole in one call. rhDock never iterates a Script over list items.
- rhDock compiles every `.cs` file in the repository and reads DLL `<Reference>` entries with a `HintPath` from the `.csproj`. It does not run MSBuild, restore NuGet packages or read the project's nullable setting: write explicit `using` directives and `#nullable enable`.
- Write C# 11, the version Rhino 8's compiler supports: no collection expressions (`[]`, `[a, b]`) and no primary constructors on classes.
- An ordinary Run creates a new instance, calls `Run(...)` once and releases it. Work inside `Run` blocks Rhino until it returns.

```csharp
#nullable enable
using System.Collections.Generic;
using System.Drawing;
using Rhino.Geometry;

namespace MyProject.Components;

public sealed class Rings
{
    public const string Name = "Rings";
    public const string Category = "Examples";

    public void Run(Point3d center, int count, double step, ref List<Circle> Circles, ref List<Color> CirclesColors, ref string Info)
    {
        Circles = new List<Circle>();
        CirclesColors = new List<Color>();
        for (var i = 1; i <= count; i++)
        {
            Circles.Add(new Circle(center, i * step));
            CirclesColors.Add(i % 2 == 0 ? Color.SteelBlue : Color.OrangeRed);
        }
        Info = count + " rings";
    }
}
```

## Inputs

- Panel controls exist for `int`, `double`, `string`, `bool`, enums (shown as a choice), `System.Drawing.Color` and `Rhino.Display.Color4f`, single or as lists and arrays.
- Geometry inputs (`GeometryBase` and its public subclasses, and `Point3d`) are linked to Rhino objects. They update when those objects change. Bind them with `rhdock_set_picks`.
- `ComponentIndex` inputs pick vertices, edges or faces of an object. They carry only the type and index: pick the object in a separate input and validate the index.
- Other input types get an Edit button only when an enabled rhDock Extension registers an editor for them. Declare plain .NET or RhinoCommon types; never reference Extension code.

## Outputs, Preview and Bake

- The Preview draws `GeometryBase` values (curves, surfaces, Breps, extrusions, meshes, SubD, points, point clouds, text dots, annotations) and the RhinoCommon value types `Point3d`, `Line`, `Polyline`, `Arc`, `Circle`, `Rectangle3d`, `Box` and `BoundingBox`. A `Polyline` is drawn as one line. Lists of these are drawn item by item.
- **Item Colors**: an output named `<Name>Colors` (a `List<Color>`, or one `Color`) next to an output `<Name>` colors the items of `<Name>` in order. Color `i` belongs to list item `i`; a null item still uses up its color, so the colors stay aligned. All the geometry inside a nested list item takes that item's color. Items past the end of the colors use the output's Preview color. Bake gives each colored item that color as its object color.
- A mesh with one vertex color per vertex is drawn with those colors.
- Meshes that carry their own colors (vertex colors or Item Colors) are drawn without wires, unless the user set a wire weight.
- Colors the user picks in a Preview Style override the Script's colors. Preview Styles belong to the user; leave them alone unless asked.
- Number, text and boolean outputs are shown as values. A `string` output named `Info` is also shown as the panel's status line.
- Preview and Bake use only the current successful Run. Changed inputs or source make outputs stale until the next Run.

## Solver Scripts

- A `ref bool Done` (or `out bool Done`) parameter makes a Solver Script. It is not an output Port.
- One instance lives across Frames. Each `rhdock_run` runs one Frame. `rhdock_solve` plays, pauses, steps or resets.
- Solving stops when `Done` is true, on pause, on an error, or when the outputs stop changing (`Info` excluded).
- Reset, an input change, a reload or a Script switch discards the instance. Static fields survive Reset within one compiled generation.

## Repository and workspace

- Keep one `.csproj`. Put Scripts in `Components/`, project rules in `Domain/` and reusable computations in `Core/`, when the repository follows that layout. Follow the repository's own `AGENTS.md`.
- `.rhdock/workspace.json` stores the selected Script, inputs, picks and Preview settings, plus recent Run Records. Run Records are history, not proof: check current results with `rhdock_run` and `rhdock_outputs`. Never edit `.rhdock/` to simulate a result.
- `dotnet build` in the repository reports the same compile errors as rhDock; it proves compilation only.
