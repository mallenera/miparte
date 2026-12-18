using Microsoft.EntityFrameworkCore;
using MiParte.Core.Application.Cuenta;

namespace MiParte.Core.Infrastructure.Persistencia;

/// <summary>
/// Implementación EF Core de <see cref="IRepositorioCuenta"/>. Cruza hogares del usuario, así que todas las consultas ignoran el
/// filtro por hogar actual; el borrado lo hace la función SQL <c>public.borrar_cuenta_usuario</c>, porque miparte_api no puede tocar
/// el esquema <c>auth</c>.
/// </summary>
public sealed class RepositorioCuenta(MiParteDbContext db) : IRepositorioCuenta
{
    /// <inheritdoc />
    public async Task<IReadOnlyList<PertenenciaCuenta>> PertenenciasAsync(Guid userId, CancellationToken ct)
    {
        var mios = await db.Miembros.IgnoreQueryFilters().AsNoTracking().Where(m => m.UserId == userId).ToListAsync(ct);
        if (mios.Count == 0) return [];

        var hogares = mios.Select(m => m.HogarId).ToList();
        var nombres = await db.Hogares.IgnoreQueryFilters().AsNoTracking()
            .Where(h => hogares.Contains(h.Id))
            .Select(h => new { h.Id, h.Nombre })
            .ToDictionaryAsync(h => h.Id, h => h.Nombre, ct);
        var otros = await db.Miembros.IgnoreQueryFilters().AsNoTracking()
            .Where(m => hogares.Contains(m.HogarId) && m.UserId != null && m.UserId != userId && m.Activo)
            .ToListAsync(ct);

        return mios
            .OrderBy(m => nombres.GetValueOrDefault(m.HogarId, ""), StringComparer.CurrentCulture)
            .Select(m => new PertenenciaCuenta(
                m.HogarId, nombres.GetValueOrDefault(m.HogarId, ""), m, otros.Where(o => o.HogarId == m.HogarId).ToList()))
            .ToList();
    }

    /// <inheritdoc />
    public async Task BorrarAsync(Guid userId, CancellationToken ct)
        => await db.Database.ExecuteSqlInterpolatedAsync($"select public.borrar_cuenta_usuario({userId})", ct);
}
