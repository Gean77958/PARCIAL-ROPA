using System.Security.Claims;
using Google.Cloud.Firestore;

// ---------------------------------------------------------------------
// Acceso: identidad y rol a partir del token de Firebase ya validado.
// ---------------------------------------------------------------------
public static class Acceso
{
    // Correos con rol de administrador, separados por coma en la variable ADMIN_EMAILS (Render).
    // Si la variable no existe, NADIE es administrador (falla de forma segura).
    static readonly HashSet<string> Admins = (Environment.GetEnvironmentVariable("ADMIN_EMAILS") ?? "")
        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(c => c.ToLowerInvariant())
        .ToHashSet();

    public static string? Uid(ClaimsPrincipal u) => u.FindFirst("user_id")?.Value ?? u.FindFirst("sub")?.Value;
    public static string? Correo(ClaimsPrincipal u) => u.FindFirst("email")?.Value;
    public static string? Nombre(ClaimsPrincipal u) => u.FindFirst("name")?.Value;

    // Por qué se exige email_verified: con correo/contraseña cualquiera puede registrarse con un correo
    // AJENO sin confirmarlo; sin esta comprobación podría hacerse pasar por el administrador.
    public static bool EsAdmin(ClaimsPrincipal u)
    {
        var verificado = string.Equals(u.FindFirst("email_verified")?.Value, "true", StringComparison.OrdinalIgnoreCase);
        var correo = Correo(u)?.ToLowerInvariant();
        return verificado && correo is not null && Admins.Contains(correo);
    }
}

// ---------------------------------------------------------------------
// Utilidades de lectura y búsqueda
// ---------------------------------------------------------------------
public static class Datos
{
    public static List<T> Leer<T>(QuerySnapshot snapshot) where T : class, IConId =>
        snapshot.Documents.Select(d => { var x = d.ConvertTo<T>(); x.Id = d.Id; return x; }).ToList();

    // IDs numéricos del catálogo inicial primero (1, 2, 3...), luego los generados por Firestore.
    public static int Orden(string id) => int.TryParse(id, out var n) ? n : int.MaxValue;

    public static string Hoy() => DateTime.UtcNow.AddHours(-5).ToString("yyyy-MM-dd HH:mm"); // Perú: UTC-5 todo el año

    // Búsqueda sin distinguir mayúsculas ni tildes ("pantalon" encuentra "Pantalón").
    public static string Normalizar(string texto) =>
        texto.ToLowerInvariant()
            .Replace('á', 'a').Replace('é', 'e').Replace('í', 'i')
            .Replace('ó', 'o').Replace('ú', 'u').Replace('ü', 'u').Replace('ñ', 'n');

    public static async Task<Usuario> ObtenerOCrearPerfilAsync(FirestoreDb db, ClaimsPrincipal user)
    {
        var uid = Acceso.Uid(user)!;
        var referencia = db.Collection("usuarios").Document(uid);
        var snap = await referencia.GetSnapshotAsync();
        if (snap.Exists)
        {
            var existente = snap.ConvertTo<Usuario>();
            existente.Id = snap.Id;
            return existente;
        }

        var correo = Acceso.Correo(user) ?? "";
        var nuevo = new Usuario
        {
            Id = uid,
            Correo = correo,
            Nombre = Acceso.Nombre(user) ?? (correo.Contains('@') ? correo.Split('@')[0] : "Cliente"),
            CreadoEn = Hoy()
        };
        await referencia.SetAsync(nuevo);
        return nuevo;
    }
}

// ---------------------------------------------------------------------
// Tarifas: envío y cupones. Viven en el servidor porque el cliente nunca debe decidir
// cuánto paga (podría modificar el JS del navegador). El frontend solo las muestra.
// ---------------------------------------------------------------------
public static class Tarifas
{
    public const double EnvioCosto = 10.0;
    public const double EnvioGratisDesde = 150.0; // se evalúa sobre el subtotal ya con el cupón aplicado

    // Cupones de demostración: porcentaje sobre el subtotal. En producción irían en Firestore
    // (con vigencia y límite de usos); aquí son fijos para mantener el alcance acotado.
    private static readonly Dictionary<string, int> Cupones = new(StringComparer.OrdinalIgnoreCase)
    {
        ["STYLEHUB10"] = 10,
        ["BIENVENIDO5"] = 5
    };

    public static int? PorcentajeCupon(string? codigo)
    {
        if (string.IsNullOrWhiteSpace(codigo)) return null;
        return Cupones.TryGetValue(codigo.Trim(), out var porcentaje) ? porcentaje : null;
    }
}

// ---------------------------------------------------------------------
// Pedidos: aquí vive la parte crítica (stock). Todo ocurre en UNA transacción.
// ---------------------------------------------------------------------
public static class PedidosServicio
{
    public static readonly string[] Estados = { "Pendiente", "Pagado", "Enviado", "Entregado", "Cancelado" };
    public static readonly string[] Metodos = { "yape", "tarjeta", "contraentrega" };

    // Por qué una transacción: dos clientes comprando la última unidad a la vez. Firestore reintenta
    // la transacción si el stock cambió entre la lectura y la escritura, así que nunca se vende de más.
    // (El lock de la versión en memoria solo funcionaba dentro de un único proceso.)
    public static Task<Pedido> CrearAsync(FirestoreDb db, Usuario cliente, NuevoPedido nuevo, string metodo)
    {
        var solicitados = nuevo.Items!
            .GroupBy(i => i.ProductoId)
            .Select(g => new NuevoItem(g.Key, g.Sum(i => i.Cantidad)))
            .ToList();

        foreach (var s in solicitados)
        {
            if (string.IsNullOrWhiteSpace(s.ProductoId)) throw new ReglaNegocioException("Producto inválido.");
            if (s.Cantidad <= 0) throw new ReglaNegocioException("La cantidad de cada producto debe ser mayor a cero.");
        }

        return db.RunTransactionAsync(async tx =>
        {
            // Regla de Firestore: TODAS las lecturas van antes de cualquier escritura.
            var snaps = new List<DocumentSnapshot>();
            foreach (var s in solicitados)
                snaps.Add(await tx.GetSnapshotAsync(db.Collection("productos").Document(s.ProductoId)));

            var contadorRef = db.Collection("contadores").Document("pedidos");
            var contador = await tx.GetSnapshotAsync(contadorRef);
            long ultimo = contador.Exists ? contador.GetValue<long>("Ultimo") : 0;

            var items = new List<ItemPedido>();
            var productosActualizados = new List<Producto>();
            var referencias = new List<DocumentReference>();

            for (var i = 0; i < solicitados.Count; i++)
            {
                var snap = snaps[i];
                var pedidoItem = solicitados[i];
                if (!snap.Exists) throw new ReglaNegocioException($"El producto {pedidoItem.ProductoId} no existe.");

                var producto = snap.ConvertTo<Producto>();
                producto.Id = snap.Id;
                if (producto.Stock < pedidoItem.Cantidad)
                    throw new ReglaNegocioException($"Stock insuficiente de \"{producto.Nombre}\" (disponible: {producto.Stock}).");

                producto.Stock -= pedidoItem.Cantidad;
                productosActualizados.Add(producto);
                referencias.Add(snap.Reference);
                // El precio lo fija el servidor: el cliente nunca envía precios.
                items.Add(new ItemPedido
                {
                    ProductoId = producto.Id,
                    Nombre = producto.Nombre,
                    Cantidad = pedidoItem.Cantidad,
                    PrecioUnitario = producto.PrecioFinal
                });
            }

            for (var i = 0; i < referencias.Count; i++) tx.Set(referencias[i], productosActualizados[i]);

            var numero = ultimo + 1; // número de pedido correlativo (#1, #2, ...)
            tx.Set(contadorRef, new Dictionary<string, object> { { "Ultimo", numero } });

            // Totales: los fija el servidor. Orden: subtotal -> cupón -> envío (gratis desde el umbral).
            var subtotal = Math.Round(items.Sum(x => x.PrecioUnitario * x.Cantidad), 2);
            var cupon = (nuevo.Cupon ?? "").Trim().ToUpperInvariant();
            double descuento = 0;
            if (cupon != "")
            {
                var porcentaje = Tarifas.PorcentajeCupon(cupon);
                if (porcentaje is null) throw new ReglaNegocioException("El cupón no es válido.");
                descuento = Math.Round(subtotal * porcentaje.Value / 100.0, 2, MidpointRounding.AwayFromZero);
            }
            var baseEnvio = subtotal - descuento;
            var envio = baseEnvio >= Tarifas.EnvioGratisDesde ? 0.0 : Tarifas.EnvioCosto;

            // Pasarela SIMULADA: "tarjeta" se registra como Pagado con una referencia SIM-.
            // Con una pasarela real (Culqi, Niubiz, Mercado Pago...) el estado Pagado solo se
            // asignaría tras verificar el cobro con el proveedor (token + webhook), nunca por lo que diga el cliente.
            var pagadoSimulado = metodo == "tarjeta";

            var creado = new Pedido
            {
                Id = numero.ToString(),
                UsuarioId = cliente.Id,
                ClienteNombre = cliente.Nombre,
                ClienteCorreo = cliente.Correo,
                ClienteTelefono = cliente.Telefono,
                Direccion = cliente.Direccion,
                Fecha = Datos.Hoy(),
                Estado = pagadoSimulado ? "Pagado" : "Pendiente",
                MetodoPago = metodo,
                Subtotal = subtotal,
                Descuento = descuento,
                Envio = envio,
                Cupon = cupon,
                ReferenciaPago = pagadoSimulado ? $"SIM-{numero:D6}" : "",
                Total = Math.Round(baseEnvio + envio, 2),
                Items = items
            };
            tx.Set(db.Collection("pedidos").Document(creado.Id), creado);
            return creado;
        });
    }

    // Cambia el estado. Si pasa a "Cancelado" devuelve las unidades al stock (misma transacción).
    // Devuelve null si el pedido no existe o no es del usuario (404: no se revela si existe).
    public static Task<Pedido?> CambiarEstadoAsync(FirestoreDb db, string id, string nuevoEstado, string uid, bool esAdmin)
    {
        return db.RunTransactionAsync<Pedido?>(async tx =>
        {
            var referencia = db.Collection("pedidos").Document(id);
            var snap = await tx.GetSnapshotAsync(referencia);
            if (!snap.Exists) return null;

            var pedido = snap.ConvertTo<Pedido>();
            pedido.Id = snap.Id;
            if (!esAdmin && pedido.UsuarioId != uid) return null;

            if (!esAdmin && !(nuevoEstado == "Cancelado" && pedido.Estado == "Pendiente"))
                throw new ReglaNegocioException("Solo puedes cancelar pedidos en estado Pendiente.");
            if (pedido.Estado == "Cancelado") throw new ReglaNegocioException("El pedido ya está cancelado.");
            if (pedido.Estado == "Entregado") throw new ReglaNegocioException("El pedido ya fue entregado.");

            if (nuevoEstado == "Cancelado")
            {
                var snaps = new List<DocumentSnapshot>();
                foreach (var item in pedido.Items)
                    snaps.Add(await tx.GetSnapshotAsync(db.Collection("productos").Document(item.ProductoId)));

                for (var i = 0; i < pedido.Items.Count; i++)
                {
                    if (!snaps[i].Exists) continue; // el producto pudo borrarse después de la compra
                    var producto = snaps[i].ConvertTo<Producto>();
                    producto.Id = snaps[i].Id;
                    producto.Stock += pedido.Items[i].Cantidad;
                    tx.Set(snaps[i].Reference, producto);
                }
            }

            pedido.Estado = nuevoEstado;
            tx.Set(referencia, pedido);
            return pedido;
        });
    }
}
