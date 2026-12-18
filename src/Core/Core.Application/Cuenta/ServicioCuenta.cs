using MiParte.Core.Domain;
using MiParte.Core.Domain.Entidades;

namespace MiParte.Core.Application.Cuenta;

/// <summary>Un hogar en el que figura el usuario, con su miembro y las demás personas con cuenta activas.</summary>
/// <param name="HogarId">Hogar.</param>
/// <param name="NombreHogar">Nombre del hogar, para los mensajes.</param>
/// <param name="Yo">Miembro del usuario en ese hogar (activo o no).</param>
/// <param name="OtrosConCuenta">Demás miembros activos vinculados a una cuenta; vacío si el hogar se queda sin nadie.</param>
public sealed record PertenenciaCuenta(Guid HogarId, string NombreHogar, Miembro Yo, IReadOnlyList<Miembro> OtrosConCuenta)
{
    /// <summary>Si al borrar la cuenta el hogar se elimina entero porque nadie más podría entrar en él.</summary>
    public bool SeElimina => OtrosConCuenta.Count == 0;
}

/// <summary>Qué hizo el borrado de una cuenta, para invalidar cachés y contestar al cliente.</summary>
/// <param name="HogaresEliminados">Hogares eliminados con todos sus datos.</param>
/// <param name="HogaresDesvinculados">Hogares compartidos en los que el miembro pasó a «sin cuenta».</param>
public sealed record CuentaBorrada(IReadOnlyList<Guid> HogaresEliminados, IReadOnlyList<Guid> HogaresDesvinculados);

/// <summary>Acceso a datos para borrar la cuenta de un usuario (cruza hogares: no depende del hogar actual).</summary>
public interface IRepositorioCuenta
{
    /// <summary>Hogares en los que figura el usuario, activo o no.</summary>
    Task<IReadOnlyList<PertenenciaCuenta>> PertenenciasAsync(Guid userId, CancellationToken ct);

    /// <summary>
    /// Borra el usuario en una sola operación: elimina los hogares en los que no queda nadie más con cuenta, desvincula su miembro de
    /// los demás (con sus gastos personales y avisos) y borra el usuario de la autenticación.
    /// </summary>
    Task BorrarAsync(Guid userId, CancellationToken ct);
}

/// <summary>
/// Borrado de la propia cuenta, que Google Play exige poder hacer desde la app. Los hogares compartidos conservan los gastos comunes
/// con el miembro como «sin cuenta» (son también las cuentas de las demás personas); los que se quedan sin nadie se eliminan.
/// </summary>
public sealed class ServicioCuenta(IRepositorioCuenta repositorio)
{
    /// <summary>Texto que hay que escribir para confirmar, como el nombre del hogar al eliminarlo: no tiene vuelta atrás.</summary>
    public const string TextoConfirmacion = "ELIMINAR";

    /// <summary>Lo que pasará con cada hogar si el usuario borra su cuenta, para enseñárselo antes de confirmar.</summary>
    public Task<IReadOnlyList<PertenenciaCuenta>> ConsultarAsync(Guid userId, CancellationToken ct) => repositorio.PertenenciasAsync(userId, ct);

    /// <summary>
    /// Borra la cuenta. Inválido si <paramref name="confirmacion"/> no es <see cref="TextoConfirmacion"/>; conflicto si en un hogar
    /// compartido el usuario es el único administrador o el único que puede gestionar permisos, porque el hogar se quedaría sin nadie
    /// que lo gestione (el mensaje nombra esos hogares).
    /// </summary>
    public async Task<Resultado<CuentaBorrada>> BorrarAsync(Guid userId, string? confirmacion, CancellationToken ct)
    {
        if (!string.Equals(confirmacion?.Trim(), TextoConfirmacion, StringComparison.Ordinal))
            return Resultado<CuentaBorrada>.Invalido($"Escribe {TextoConfirmacion} para confirmar que quieres borrar tu cuenta.");

        var pertenencias = await repositorio.PertenenciasAsync(userId, ct);
        var bloqueados = pertenencias.Where(DejariaSinGestion).Select(p => $"«{p.NombreHogar}»").ToList();
        if (bloqueados.Count > 0)
            return Resultado<CuentaBorrada>.Conflicto(
                $"En {string.Join(", ", bloqueados)} eres la única persona que administra el grupo o gestiona sus permisos. Da ese papel " +
                "a otra persona con cuenta en Configuración del hogar, o elimina el hogar, antes de borrar tu cuenta.");

        await repositorio.BorrarAsync(userId, ct);
        return Resultado<CuentaBorrada>.Ok(new CuentaBorrada(
            pertenencias.Where(p => p.SeElimina).Select(p => p.HogarId).ToList(),
            pertenencias.Where(p => !p.SeElimina).Select(p => p.HogarId).ToList()));
    }

    /// <summary>
    /// Si desvincular al miembro dejaría el hogar sin administrador o sin nadie con <c>permisos.gestionar</c>, las mismas garantías
    /// que <see cref="Miembros.ServicioMiembros"/> exige al cambiar un rol o desactivar a alguien.
    /// </summary>
    public static bool DejariaSinGestion(PertenenciaCuenta p)
    {
        if (p.SeElimina || !p.Yo.Activo) return false;
        var unicoAdmin = p.Yo.Rol == RolMiembro.Admin && !p.OtrosConCuenta.Any(o => o.Rol == RolMiembro.Admin);
        var unicoGestor = CatalogoPermisos.Efectivos(p.Yo).Contains(CatalogoPermisos.PermisosGestionar)
            && !p.OtrosConCuenta.Any(o => CatalogoPermisos.Efectivos(o).Contains(CatalogoPermisos.PermisosGestionar));
        return unicoAdmin || unicoGestor;
    }
}
