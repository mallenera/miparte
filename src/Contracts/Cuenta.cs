namespace MiParte.Contracts;

/// <summary>Qué pasará con un hogar al borrar la cuenta (<c>GET /api/cuenta</c>).</summary>
/// <param name="HogarId">Hogar.</param>
/// <param name="Nombre">Nombre del hogar.</param>
/// <param name="SeElimina">True si nadie más con cuenta queda en él y se elimina con todos sus datos; false si se conserva para los demás.</param>
/// <param name="Bloquea">True si el usuario es el único que lo administra o gestiona sus permisos: hay que resolverlo antes de borrar.</param>
public record HogarAlBorrarCuenta(Guid HogarId, string Nombre, bool SeElimina, bool Bloquea);

/// <summary>Vista previa del borrado de la cuenta (<c>GET /api/cuenta</c>).</summary>
/// <param name="Hogares">Hogares en los que figura el usuario y lo que pasará con cada uno.</param>
/// <param name="TextoConfirmacion">Texto que hay que enviar en <c>DELETE /api/cuenta?confirmacion=</c>.</param>
public record CuentaResponse(IReadOnlyList<HogarAlBorrarCuenta> Hogares, string TextoConfirmacion);
