// Modelos. [FirestoreData]/[FirestoreProperty] indican qué se guarda en Firestore;
// [FirestoreDocumentId] enlaza la propiedad Id con el ID del documento (no se duplica como campo).
// ASP.NET Core serializa a JSON en camelCase (CategoriaId -> "categoriaId").
using Google.Cloud.Firestore;

public interface IConId { string Id { get; set; } }

[FirestoreData]
public class Categoria : IConId
{
    [FirestoreDocumentId] public string Id { get; set; } = "";
    [FirestoreProperty] public string Nombre { get; set; } = "";
    [FirestoreProperty] public string Descripcion { get; set; } = "";
}

[FirestoreData]
public class Producto : IConId
{
    [FirestoreDocumentId] public string Id { get; set; } = "";
    [FirestoreProperty] public string Codigo { get; set; } = "";
    [FirestoreProperty] public string Nombre { get; set; } = "";
    [FirestoreProperty] public string CategoriaId { get; set; } = "";
    [FirestoreProperty] public string Genero { get; set; } = "";
    [FirestoreProperty] public string Talla { get; set; } = "";
    [FirestoreProperty] public string Color { get; set; } = "";
    // Firestore no tiene tipo decimal: se usa double y se redondea a 2 decimales al calcular.
    [FirestoreProperty] public double Precio { get; set; }
    [FirestoreProperty] public int Stock { get; set; }
    [FirestoreProperty] public string Marca { get; set; } = "";
    [FirestoreProperty] public string Material { get; set; } = "";
    [FirestoreProperty] public string Temporada { get; set; } = "";
    [FirestoreProperty] public int Descuento { get; set; }
    [FirestoreProperty] public string Imagen { get; set; } = "";
    [FirestoreProperty] public string Descripcion { get; set; } = "";

    // Calculada (sin atributo: no se guarda). El servidor es la única fuente de verdad del precio final.
    public double PrecioFinal =>
        Math.Round(Precio * (100 - Descuento) / 100.0, 2, MidpointRounding.AwayFromZero);
}

[FirestoreData]
public class Promocion : IConId
{
    [FirestoreDocumentId] public string Id { get; set; } = "";
    [FirestoreProperty] public string Titulo { get; set; } = "";
    [FirestoreProperty] public string Descripcion { get; set; } = "";
    [FirestoreProperty] public int Descuento { get; set; }
    [FirestoreProperty] public string CategoriaId { get; set; } = "";
    [FirestoreProperty] public string VigenteHasta { get; set; } = "";
}

// Perfil del cliente. El ID del documento es el uid de Firebase Authentication.
[FirestoreData]
public class Usuario : IConId
{
    [FirestoreDocumentId] public string Id { get; set; } = "";
    [FirestoreProperty] public string Nombre { get; set; } = "";
    [FirestoreProperty] public string Correo { get; set; } = "";
    [FirestoreProperty] public string Telefono { get; set; } = "";
    [FirestoreProperty] public string Direccion { get; set; } = "";
    [FirestoreProperty] public string CreadoEn { get; set; } = "";
}

[FirestoreData]
public class ItemPedido
{
    [FirestoreProperty] public string ProductoId { get; set; } = "";
    [FirestoreProperty] public string Nombre { get; set; } = "";
    [FirestoreProperty] public int Cantidad { get; set; }
    [FirestoreProperty] public double PrecioUnitario { get; set; }
}

[FirestoreData]
public class Pedido : IConId
{
    [FirestoreDocumentId] public string Id { get; set; } = "";
    [FirestoreProperty] public string UsuarioId { get; set; } = "";
    [FirestoreProperty] public string ClienteNombre { get; set; } = "";
    [FirestoreProperty] public string ClienteCorreo { get; set; } = "";
    [FirestoreProperty] public string ClienteTelefono { get; set; } = "";
    [FirestoreProperty] public string Direccion { get; set; } = "";
    [FirestoreProperty] public string Fecha { get; set; } = "";
    [FirestoreProperty] public string Estado { get; set; } = "Pendiente";
    [FirestoreProperty] public string MetodoPago { get; set; } = "";
    // Desglose calculado SIEMPRE por el servidor: subtotal - descuento (cupón) + envío = total.
    [FirestoreProperty] public double Subtotal { get; set; }
    [FirestoreProperty] public double Descuento { get; set; }
    [FirestoreProperty] public double Envio { get; set; }
    [FirestoreProperty] public string Cupon { get; set; } = "";
    // Referencia de la pasarela. En modo demostración empieza con "SIM-" (no hay cobro real).
    [FirestoreProperty] public string ReferenciaPago { get; set; } = "";
    [FirestoreProperty] public double Total { get; set; }
    [FirestoreProperty] public List<ItemPedido> Items { get; set; } = new();
}

// DTOs de entrada: lo único que el cliente puede enviar.
public record NuevoPedido(List<NuevoItem>? Items, string? MetodoPago, string? Telefono, string? Direccion, string? Cupon);
public record CuponConsulta(string? Codigo);
public record NuevoItem(string ProductoId, int Cantidad);
public record CambioEstado(string Estado);
public record PerfilEdicion(string? Nombre, string? Telefono, string? Direccion);

// Error de regla de negocio (stock insuficiente, estado inválido...): se responde 400 con su mensaje.
public class ReglaNegocioException(string mensaje) : Exception(mensaje);
