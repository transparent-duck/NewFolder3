using DeepDungeon.MechanicGeometry;

namespace MasterPlayer.MechanicRuntime;

public abstract record MechanicDrawCommand(uint Color);

public sealed record MechanicDrawZoneCircle(WPos Center, float Radius, uint Color, bool Outline = false, float Thickness = 1f) : MechanicDrawCommand(Color);
public sealed record MechanicDrawZoneDonut(WPos Center, float InnerRadius, float OuterRadius, uint Color, bool Outline = false, float Thickness = 1f) : MechanicDrawCommand(Color);
public sealed record MechanicDrawZoneCone(WPos Center, float InnerRadius, float OuterRadius, Angle Direction, Angle HalfAngle, uint Color, bool Outline = false, float Thickness = 1f) : MechanicDrawCommand(Color);
public sealed record MechanicDrawZoneRect(WPos Origin, WDir Direction, float LenFront, float LenBack, float HalfWidth, uint Color, bool Outline = false, float Thickness = 1f) : MechanicDrawCommand(Color);
public sealed record MechanicDrawZoneCapsule(WPos Start, WDir Direction, float Radius, float Length, uint Color, bool Outline = false, float Thickness = 1f) : MechanicDrawCommand(Color);
public sealed record MechanicDrawZoneArcCapsule(WPos Start, WPos OrbitCenter, Angle AngularLength, float Radius, uint Color, bool Outline = false, float Thickness = 1f) : MechanicDrawCommand(Color);
public sealed record MechanicDrawZoneCross(WPos Origin, Angle Rotation, float Range, float HalfWidth, uint Color, bool Outline = false, float Thickness = 1f) : MechanicDrawCommand(Color);
public sealed record MechanicDrawZoneTriangles(WPos[] Vertices, uint Color) : MechanicDrawCommand(Color);
public sealed record MechanicDrawPolygonPart(WPos[] Exterior, WPos[][] Holes);
public sealed record MechanicDrawComplexPoly(int Key, MechanicDrawPolygonPart[] Parts, uint Color, bool Outline = false, float Thickness = 1f) : MechanicDrawCommand(Color);
public sealed record MechanicDrawLine(WPos A, WPos B, uint Color, float Thickness = 1f) : MechanicDrawCommand(Color);
public sealed record MechanicDrawPolyline(WPos[] Vertices, bool Closed, uint Color, float Thickness = 1f) : MechanicDrawCommand(Color);
public sealed record MechanicDrawTriangle(WPos A, WPos B, WPos C, uint Color, bool Filled = false, float Thickness = 1f) : MechanicDrawCommand(Color);
public sealed record MechanicDrawQuad(WPos A, WPos B, WPos C, WPos D, uint Color, float Thickness = 1f) : MechanicDrawCommand(Color);
public sealed record MechanicDrawTextWorld(WPos Position, string Text, uint Color, float FontSize) : MechanicDrawCommand(Color);
public sealed record MechanicDrawIconWorld(WPos Position, int Icon, uint Color, float FontSize) : MechanicDrawCommand(Color);
public sealed record MechanicDrawCardinalNames(uint ColorN, uint ColorE, uint ColorS, uint ColorW, float FontSize) : MechanicDrawCommand(ColorN);
public sealed record MechanicDrawEye(WPos Position, bool Danger, uint Color) : MechanicDrawCommand(Color);
