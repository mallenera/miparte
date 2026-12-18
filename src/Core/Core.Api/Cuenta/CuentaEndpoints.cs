using Microsoft.AspNetCore.Mvc;
using MiParte.Contracts;
using MiParte.Core.Api.Gastos;
using MiParte.Core.Api.Hogares;
using MiParte.Core.Api.Seguridad;
using MiParte.Core.Application.Cuenta;

namespace MiParte.Core.Api.Cuenta;

/// <summary>
/// Cuenta del usuario autenticado: vista previa y borrado (Google Play exige poder borrar la cuenta desde la app). No dependen del
/// hogar actual: actúan sobre todos los hogares del usuario. Solo traducen HTTP y delegan en <see cref="ServicioCuenta"/>.
/// </summary>
public static class CuentaEndpoints
{
    /// <summary>Registra GET /api/cuenta y DELETE /api/cuenta, con autorización y sin hogar actual.</summary>
    public static IEndpointRouteBuilder MapCuenta(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/cuenta", ConsultarAsync)
            .RequireAuthorization()
            .WithMetadata(new SinHogarActual());

        app.MapDelete("/api/cuenta", BorrarAsync)
            .RequireAuthorization()
            .NoDisponibleEnDemo() // la cuenta demo es compartida: borrarla dejaría la demo sin usuario
            .RequireRateLimiting(LimitacionPeticiones.Costosa)
            .WithMetadata(new SinHogarActual());

        return app;
    }

    /// <summary>GET /api/cuenta: qué pasará con cada hogar del usuario si borra su cuenta. 401 sin claim "sub".</summary>
    private static async Task<IResult> ConsultarAsync(HttpContext ctx, [FromServices] ServicioCuenta servicio, CancellationToken ct)
    {
        if (!TryUsuario(ctx, out var userId)) return Results.Unauthorized();

        var hogares = (await servicio.ConsultarAsync(userId, ct))
            .Select(p => new HogarAlBorrarCuenta(p.HogarId, p.NombreHogar, p.SeElimina, ServicioCuenta.DejariaSinGestion(p)))
            .ToList();
        return Results.Ok(new CuentaResponse(hogares, ServicioCuenta.TextoConfirmacion));
    }

    /// <summary>
    /// DELETE /api/cuenta?confirmacion=ELIMINAR: borra la cuenta sin vuelta atrás. 204 si se borra; 400 sin la confirmación; 409 si en
    /// algún hogar compartido es el único que lo administra o gestiona permisos; 403 en la cuenta demo; 401 sin claim "sub".
    /// </summary>
    private static async Task<IResult> BorrarAsync(
        [FromQuery] string? confirmacion, HttpContext ctx, [FromServices] ServicioCuenta servicio, [FromServices] CacheAcceso cache,
        CancellationToken ct)
    {
        if (!TryUsuario(ctx, out var userId)) return Results.Unauthorized();

        var r = await servicio.BorrarAsync(userId, confirmacion, ct);
        if (r.Error is { } error) return ApiComun.Respuesta(error);

        // HogarActualMiddleware solo invalida tras escribir en rutas de miembros y hogares: aquí cambian los de varios hogares a la vez.
        cache.InvalidarUsuario(userId);
        foreach (var hogar in r.Valor!.HogaresEliminados.Concat(r.Valor.HogaresDesvinculados)) cache.InvalidarHogar(hogar);
        return Results.NoContent();
    }

    /// <summary>Obtiene el id del usuario autenticado del claim "sub"; false si falta o no es un GUID.</summary>
    private static bool TryUsuario(HttpContext ctx, out Guid userId)
        => Guid.TryParse(ctx.User.FindFirst("sub")?.Value, out userId);
}
