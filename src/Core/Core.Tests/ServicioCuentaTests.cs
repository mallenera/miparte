using MiParte.Core.Application;
using MiParte.Core.Application.Cuenta;
using MiParte.Core.Domain;
using MiParte.Core.Domain.Entidades;

namespace MiParte.Core.Tests;

/// <summary>Borrado de la propia cuenta sin HTTP ni base de datos: confirmación y garantías de gestión de los hogares compartidos.</summary>
public class ServicioCuentaTests
{
    private readonly Guid _usuario = Guid.NewGuid();
    private readonly RepositorioFalso _repo = new();

    private ServicioCuenta Servicio => new(_repo);

    private Miembro Miembro(Guid hogar, RolMiembro rol, Guid? usuario = null, List<string>? permisos = null, bool activo = true)
        => new() { Id = Guid.NewGuid(), HogarId = hogar, Nombre = "x", Tipo = TipoMiembro.Adulto, Rol = rol, UserId = usuario ?? Guid.NewGuid(), Permisos = permisos, Activo = activo };

    private PertenenciaCuenta Pertenencia(string nombre, Miembro yo, params Miembro[] otros) => new(yo.HogarId, nombre, yo, otros);

    [Fact]
    public async Task Borrar_SinTextoDeConfirmacion_EsInvalido_YNoBorra()
    {
        var r = await Servicio.BorrarAsync(_usuario, "eliminar", default);

        Assert.Equal(TipoError.Invalido, r.Error?.Tipo);
        Assert.False(_repo.Borrado);
    }

    [Fact]
    public async Task Borrar_HogarSinNadieMas_SeElimina()
    {
        var h = Guid.NewGuid();
        _repo.Pertenencias.Add(Pertenencia("Casa", Miembro(h, RolMiembro.Admin, _usuario)));

        var r = await Servicio.BorrarAsync(_usuario, " ELIMINAR ", default);

        Assert.Null(r.Error);
        Assert.True(_repo.Borrado);
        Assert.Equal([h], r.Valor!.HogaresEliminados);
        Assert.Empty(r.Valor.HogaresDesvinculados);
    }

    [Fact]
    public async Task Borrar_UnicoAdminDeHogarCompartido_EsConflicto_YNombraElHogar()
    {
        var h = Guid.NewGuid();
        _repo.Pertenencias.Add(Pertenencia("Piso", Miembro(h, RolMiembro.Admin, _usuario), Miembro(h, RolMiembro.Miembro)));

        var r = await Servicio.BorrarAsync(_usuario, ServicioCuenta.TextoConfirmacion, default);

        Assert.Equal(TipoError.Conflicto, r.Error?.Tipo);
        Assert.Contains("«Piso»", r.Error!.Mensaje);
        Assert.False(_repo.Borrado);
    }

    [Fact]
    public async Task Borrar_UnicoQueGestionaPermisos_EsConflicto_AunqueHayaOtroAdmin()
    {
        var h = Guid.NewGuid();
        var otroAdminSinGestion = Miembro(h, RolMiembro.Admin, permisos: [CatalogoPermisos.GastosCrear]);
        _repo.Pertenencias.Add(Pertenencia("Piso", Miembro(h, RolMiembro.Admin, _usuario), otroAdminSinGestion));

        var r = await Servicio.BorrarAsync(_usuario, ServicioCuenta.TextoConfirmacion, default);

        Assert.Equal(TipoError.Conflicto, r.Error?.Tipo);
    }

    [Fact]
    public async Task Borrar_ConOtroAdmin_DesvinculaDelHogarCompartido()
    {
        var h = Guid.NewGuid();
        _repo.Pertenencias.Add(Pertenencia("Piso", Miembro(h, RolMiembro.Admin, _usuario), Miembro(h, RolMiembro.Admin)));

        var r = await Servicio.BorrarAsync(_usuario, ServicioCuenta.TextoConfirmacion, default);

        Assert.Null(r.Error);
        Assert.Equal([h], r.Valor!.HogaresDesvinculados);
    }

    [Fact]
    public async Task Borrar_MiembroNormalOInactivo_NoBloquea()
    {
        var h1 = Guid.NewGuid();
        var h2 = Guid.NewGuid();
        _repo.Pertenencias.Add(Pertenencia("Uno", Miembro(h1, RolMiembro.Miembro, _usuario), Miembro(h1, RolMiembro.Admin)));
        _repo.Pertenencias.Add(Pertenencia("Dos", Miembro(h2, RolMiembro.Admin, _usuario, activo: false), Miembro(h2, RolMiembro.Miembro)));

        var r = await Servicio.BorrarAsync(_usuario, ServicioCuenta.TextoConfirmacion, default);

        Assert.Null(r.Error);
        Assert.True(_repo.Borrado);
    }

    private sealed class RepositorioFalso : IRepositorioCuenta
    {
        public List<PertenenciaCuenta> Pertenencias { get; } = [];
        public bool Borrado { get; private set; }

        public Task<IReadOnlyList<PertenenciaCuenta>> PertenenciasAsync(Guid userId, CancellationToken ct)
            => Task.FromResult<IReadOnlyList<PertenenciaCuenta>>(Pertenencias);

        public Task BorrarAsync(Guid userId, CancellationToken ct)
        {
            Borrado = true;
            return Task.CompletedTask;
        }
    }
}
