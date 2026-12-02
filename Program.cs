using System.Security.Claims;
using System.Text.RegularExpressions;
using Google.Apis.Auth.OAuth2;
using Google.Cloud.Firestore;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Tokens;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddOpenApi();

var projectId = Environment.GetEnvironmentVariable("FIREBASE_PROJECT_ID") ?? "stylehub-gean";

// ---------------------------------------------------------------------
// Firestore. En Render: variable FIREBASE_SERVICE_ACCOUNT_JSON con el JSON completo de la
// cuenta de servicio. En local: GOOGLE_APPLICATION_CREDENTIALS con la ruta al archivo.
// El navegador NUNCA habla con Firestore: solo esta API, que guarda la llave administrativa.
// ---------------------------------------------------------------------
builder.Services.AddSingleton(_ =>
{
    var json = Environment.GetEnvironmentVariable("FIREBASE_SERVICE_ACCOUNT_JSON");
    if (!string.IsNullOrWhiteSpace(json))
        return new FirestoreDbBuilder { ProjectId = projectId, Credential = GoogleCredential.FromJson(json) }.Build();

    var ruta = Environment.GetEnvironmentVariable("GOOGLE_APPLICATION_CREDENTIALS");
    if (!string.IsNullOrWhiteSpace(ruta))
        return new FirestoreDbBuilder { ProjectId = projectId, Credential = GoogleCredential.FromFile(ruta) }.Build();

    throw new InvalidOperationException(
        "Falta FIREBASE_SERVICE_ACCOUNT_JSON (Render) o GOOGLE_APPLICATION_CREDENTIALS (local).");
});

// ---------------------------------------------------------------------
// Autenticación: el navegador inicia sesión con Firebase Authentication y envía su ID token
// en "Authorization: Bearer ...". Aquí solo se VALIDA (firma, emisor, audiencia y vigencia);
// las claves públicas de Google se descargan solas desde el "Authority".
// ---------------------------------------------------------------------
builder.Services
    .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(opciones =>
    {
        opciones.Authority = $"https://securetoken.google.com/{projectId}";
        opciones.MapInboundClaims = false; // conserva los nombres originales del token ("email", "user_id"...)
        opciones.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidIssuer = $"https://securetoken.google.com/{projectId}",
            ValidateAudience = true,
            ValidAudience = projectId,
            ValidateLifetime = true
        };
    });

builder.Services.AddAuthorizationBuilder()
    .AddPolicy("Admin", politica => politica
        .RequireAuthenticatedUser()
        .RequireAssertion(contexto => Acceso.EsAdmin(contexto.User)));

// CORS: solo los dominios del frontend (antes era AllowAnyOrigin; con login ya no conviene).
var origenesPorDefecto = string.Join(',', new[]
{
    "https://stylehub-gean.web.app", "https://stylehub-gean.firebaseapp.com",
    "http://localhost:4173", "http://localhost:5173", "http://127.0.0.1:4173", "http://127.0.0.1:5173"
});
var origenes = (Environment.GetEnvironmentVariable("ALLOWED_ORIGINS") ?? origenesPorDefecto)
    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

builder.Services.AddCors(o => o.AddDefaultPolicy(p => p.WithOrigins(origenes).AllowAnyHeader().AllowAnyMethod()));

var app = builder.Build();

if (app.Environment.IsDevelopment()) app.MapOpenApi();

app.UseCors();
app.UseAuthentication();
app.UseAuthorization();

// Catálogo inicial: solo se carga si Firestore está vacío.
try { await Seed.SiEstaVacioAsync(app.Services.GetRequiredService<FirestoreDb>(), app.Logger); }
catch (Exception ex) { app.Logger.LogError(ex, "No se pudo cargar el catálogo inicial (revisa las credenciales de Firestore)."); }

// =====================================================================
// GENERAL
// =====================================================================
app.MapGet("/", () => "API Tienda de ropa funcionando");

app.MapGet("/api", () => Results.Ok(new
{
    recursos = new[] { "productos", "categorias", "promociones", "pedidos", "me" }
}));

// /health comprueba de verdad la conexión con Firestore (útil para depurar en Render).
app.MapGet("/health", async (FirestoreDb db) =>
{
    try
    {
        await db.Collection("categorias").Limit(1).GetSnapshotAsync();
        return Results.Ok(new { status = "ok", firestore = "ok", proyecto = projectId });
    }
    catch (Exception ex)
    {
        return Results.Json(new { status = "error", firestore = ex.GetType().Name }, statusCode: 503);
    }
});

// =====================================================================
// PERFIL DEL USUARIO LOGUEADO
// =====================================================================
object PerfilDto(Usuario u, ClaimsPrincipal user) => new
{
    id = u.Id, nombre = u.Nombre, correo = u.Correo, telefono = u.Telefono, direccion = u.Direccion,
    rol = Acceso.EsAdmin(user) ? "admin" : "cliente"
};

app.MapGet("/api/me", async (ClaimsPrincipal user, FirestoreDb db) =>
    Results.Ok(PerfilDto(await Datos.ObtenerOCrearPerfilAsync(db, user), user)))
    .RequireAuthorization();

app.MapPut("/api/me", async (PerfilEdicion datos, ClaimsPrincipal user, FirestoreDb db) =>
{
    if (!string.IsNullOrWhiteSpace(datos.Telefono) && !Regex.IsMatch(datos.Telefono.Trim(), @"^[0-9+ ]{7,15}$"))
        return Results.BadRequest(new { message = "El teléfono no es válido." });

    var perfil = await Datos.ObtenerOCrearPerfilAsync(db, user);
    if (!string.IsNullOrWhiteSpace(datos.Nombre)) perfil.Nombre = datos.Nombre.Trim();
    if (datos.Telefono is not null) perfil.Telefono = datos.Telefono.Trim();
    if (datos.Direccion is not null) perfil.Direccion = datos.Direccion.Trim();
    await db.Collection("usuarios").Document(perfil.Id).SetAsync(perfil);
    return Results.Ok(PerfilDto(perfil, user));
}).RequireAuthorization();

// =====================================================================
// CATEGORÍAS  (lectura pública; escritura solo administrador)
// =====================================================================
app.MapGet("/api/categorias", async (FirestoreDb db) =>
{
    var lista = Datos.Leer<Categoria>(await db.Collection("categorias").GetSnapshotAsync());
    return Results.Ok(lista.OrderBy(c => Datos.Orden(c.Id)).ThenBy(c => c.Nombre));
});

app.MapGet("/api/categorias/{id}", async (string id, FirestoreDb db) =>
{
    var snap = await db.Collection("categorias").Document(id).GetSnapshotAsync();
    if (!snap.Exists) return Results.NotFound(new { message = "Categoría no encontrada." });
    var categoria = snap.ConvertTo<Categoria>();
    categoria.Id = snap.Id;
    return Results.Ok(categoria);
});

app.MapPost("/api/categorias", async (Categoria nueva, FirestoreDb db) =>
{
    if (string.IsNullOrWhiteSpace(nueva.Nombre))
        return Results.BadRequest(new { message = "El nombre de la categoría es obligatorio." });

    var doc = db.Collection("categorias").Document();
    nueva.Id = doc.Id;
    await doc.SetAsync(nueva);
    return Results.Created($"/api/categorias/{nueva.Id}", nueva);
}).RequireAuthorization("Admin");

app.MapPut("/api/categorias/{id}", async (string id, Categoria actualizada, FirestoreDb db) =>
{
    var doc = db.Collection("categorias").Document(id);
    if (!(await doc.GetSnapshotAsync()).Exists) return Results.NotFound(new { message = "Categoría no encontrada." });
    if (string.IsNullOrWhiteSpace(actualizada.Nombre))
        return Results.BadRequest(new { message = "El nombre de la categoría es obligatorio." });

    actualizada.Id = id;
    await doc.SetAsync(actualizada);
    return Results.Ok(actualizada);
}).RequireAuthorization("Admin");

app.MapDelete("/api/categorias/{id}", async (string id, FirestoreDb db) =>
{
    var doc = db.Collection("categorias").Document(id);
    if (!(await doc.GetSnapshotAsync()).Exists) return Results.NotFound(new { message = "Categoría no encontrada." });

    // Integridad referencial: no se puede borrar una categoría con productos.
    var conProductos = await db.Collection("productos").WhereEqualTo("CategoriaId", id).Limit(1).GetSnapshotAsync();
    if (conProductos.Count > 0)
        return Results.Conflict(new { message = "No se puede eliminar: hay productos en esta categoría." });

    await doc.DeleteAsync();
    return Results.NoContent();
}).RequireAuthorization("Admin");

// =====================================================================
// PRODUCTOS (?categoriaId=&q=&genero=&min=&max=&soloOferta=)
// El catálogo es pequeño: se lee la colección y se filtra en memoria.
// Con miles de productos habría que filtrar en Firestore con índices (trade-off de escala).
// =====================================================================
app.MapGet("/api/productos", async (FirestoreDb db, string? categoriaId, string? q, string? genero,
                                    double? min, double? max, bool? soloOferta) =>
{
    IEnumerable<Producto> resultado = Datos.Leer<Producto>(await db.Collection("productos").GetSnapshotAsync());

    if (!string.IsNullOrWhiteSpace(categoriaId))
        resultado = resultado.Where(p => p.CategoriaId == categoriaId);

    if (!string.IsNullOrWhiteSpace(q))
    {
        var buscado = Datos.Normalizar(q);
        resultado = resultado.Where(p =>
            Datos.Normalizar(p.Nombre).Contains(buscado) ||
            Datos.Normalizar(p.Marca).Contains(buscado) ||
            Datos.Normalizar(p.Color).Contains(buscado));
    }

    if (!string.IsNullOrWhiteSpace(genero))
        resultado = resultado.Where(p => p.Genero.Equals(genero, StringComparison.OrdinalIgnoreCase));

    // El rango de precio se aplica sobre el precio FINAL (con descuento).
    if (min.HasValue) resultado = resultado.Where(p => p.PrecioFinal >= min.Value);
    if (max.HasValue) resultado = resultado.Where(p => p.PrecioFinal <= max.Value);
    if (soloOferta == true) resultado = resultado.Where(p => p.Descuento > 0);

    return Results.Ok(resultado.OrderBy(p => Datos.Orden(p.Id)).ThenBy(p => p.Nombre).ToList());
});

app.MapGet("/api/productos/{id}", async (string id, FirestoreDb db) =>
{
    var snap = await db.Collection("productos").Document(id).GetSnapshotAsync();
    if (!snap.Exists) return Results.NotFound(new { message = "Producto no encontrado." });
    var producto = snap.ConvertTo<Producto>();
    producto.Id = snap.Id;
    return Results.Ok(producto);
});

async Task<string?> ValidarProductoAsync(Producto p, FirestoreDb db)
{
    if (string.IsNullOrWhiteSpace(p.Nombre)) return "El nombre del producto es obligatorio.";
    if (p.Precio <= 0) return "El precio debe ser mayor a cero.";
    if (p.Stock < 0) return "El stock no puede ser negativo.";
    if (p.Descuento < 0 || p.Descuento > 100) return "El descuento debe estar entre 0 y 100.";
    if (string.IsNullOrWhiteSpace(p.CategoriaId) ||
        !(await db.Collection("categorias").Document(p.CategoriaId).GetSnapshotAsync()).Exists)
        return "La categoría indicada no existe.";
    return null;
}

app.MapPost("/api/productos", async (Producto nuevo, FirestoreDb db) =>
{
    var error = await ValidarProductoAsync(nuevo, db);
    if (error is not null) return Results.BadRequest(new { message = error });

    var doc = db.Collection("productos").Document();
    nuevo.Id = doc.Id;
    await doc.SetAsync(nuevo);
    return Results.Created($"/api/productos/{nuevo.Id}", nuevo);
}).RequireAuthorization("Admin");

app.MapPut("/api/productos/{id}", async (string id, Producto actualizado, FirestoreDb db) =>
{
    var doc = db.Collection("productos").Document(id);
    if (!(await doc.GetSnapshotAsync()).Exists) return Results.NotFound(new { message = "Producto no encontrado." });

    var error = await ValidarProductoAsync(actualizado, db);
    if (error is not null) return Results.BadRequest(new { message = error });

    actualizado.Id = id;
    await doc.SetAsync(actualizado);
    return Results.Ok(actualizado);
}).RequireAuthorization("Admin");

app.MapDelete("/api/productos/{id}", async (string id, FirestoreDb db) =>
{
    var doc = db.Collection("productos").Document(id);
    if (!(await doc.GetSnapshotAsync()).Exists) return Results.NotFound(new { message = "Producto no encontrado." });
    await doc.DeleteAsync();
    return Results.NoContent();
}).RequireAuthorization("Admin");

// =====================================================================
// PROMOCIONES
// =====================================================================
app.MapGet("/api/promociones", async (FirestoreDb db, string? categoriaId) =>
{
    IEnumerable<Promocion> lista = Datos.Leer<Promocion>(await db.Collection("promociones").GetSnapshotAsync());
    if (!string.IsNullOrWhiteSpace(categoriaId)) lista = lista.Where(p => p.CategoriaId == categoriaId);
    return Results.Ok(lista.OrderBy(p => Datos.Orden(p.Id)).ToList());
});

app.MapGet("/api/promociones/{id}", async (string id, FirestoreDb db) =>
{
    var snap = await db.Collection("promociones").Document(id).GetSnapshotAsync();
    if (!snap.Exists) return Results.NotFound(new { message = "Promoción no encontrada." });
    var promo = snap.ConvertTo<Promocion>();
    promo.Id = snap.Id;
    return Results.Ok(promo);
});

app.MapPost("/api/promociones", async (Promocion nueva, FirestoreDb db) =>
{
    if (string.IsNullOrWhiteSpace(nueva.Titulo))
        return Results.BadRequest(new { message = "El título de la promoción es obligatorio." });
    if (nueva.Descuento < 1 || nueva.Descuento > 100)
        return Results.BadRequest(new { message = "El descuento debe estar entre 1 y 100." });

    var doc = db.Collection("promociones").Document();
    nueva.Id = doc.Id;
    await doc.SetAsync(nueva);
    return Results.Created($"/api/promociones/{nueva.Id}", nueva);
}).RequireAuthorization("Admin");

app.MapDelete("/api/promociones/{id}", async (string id, FirestoreDb db) =>
{
    var doc = db.Collection("promociones").Document(id);
    if (!(await doc.GetSnapshotAsync()).Exists) return Results.NotFound(new { message = "Promoción no encontrada." });
    await doc.DeleteAsync();
    return Results.NoContent();
}).RequireAuthorization("Admin");

// =====================================================================
// PEDIDOS  (requieren login; cada cliente solo ve los suyos, el admin ve todos)
// =====================================================================
app.MapGet("/api/pedidos", async (ClaimsPrincipal user, FirestoreDb db, string? estado) =>
{
    var coleccion = db.Collection("pedidos");
    var consulta = Acceso.EsAdmin(user) ? (Query)coleccion : coleccion.WhereEqualTo("UsuarioId", Acceso.Uid(user));
    IEnumerable<Pedido> lista = Datos.Leer<Pedido>(await consulta.GetSnapshotAsync());
    if (!string.IsNullOrWhiteSpace(estado)) lista = lista.Where(p => p.Estado == estado);
    // Orden en memoria: filtrar + ordenar en Firestore exigiría crear un índice compuesto.
    return Results.Ok(lista.OrderByDescending(p => Datos.Orden(p.Id)).ToList());
}).RequireAuthorization();

app.MapGet("/api/pedidos/{id}", async (string id, ClaimsPrincipal user, FirestoreDb db) =>
{
    var snap = await db.Collection("pedidos").Document(id).GetSnapshotAsync();
    if (!snap.Exists) return Results.NotFound(new { message = "Pedido no encontrado." });
    var pedido = snap.ConvertTo<Pedido>();
    pedido.Id = snap.Id;
    // 404 (y no 403) para no revelar que el pedido existe.
    if (pedido.UsuarioId != Acceso.Uid(user) && !Acceso.EsAdmin(user))
        return Results.NotFound(new { message = "Pedido no encontrado." });
    return Results.Ok(pedido);
}).RequireAuthorization();

// Datos públicos de tarifas: el frontend los usa solo para MOSTRAR el envío; el cobro real lo calcula CrearAsync.
app.MapGet("/api/tienda", () => Results.Ok(new
{
    envioCosto = Tarifas.EnvioCosto,
    envioGratisDesde = Tarifas.EnvioGratisDesde
}));

// Valida un cupón antes de pagar (solo informa el porcentaje; al crear el pedido se valida otra vez).
app.MapPost("/api/cupones/validar", (CuponConsulta consulta) =>
{
    var porcentaje = Tarifas.PorcentajeCupon(consulta.Codigo);
    if (porcentaje is null) return Results.NotFound(new { message = "Ese cupón no existe o ya no está vigente." });
    return Results.Ok(new { codigo = consulta.Codigo!.Trim().ToUpperInvariant(), porcentaje = porcentaje.Value });
});

app.MapPost("/api/pedidos", async (NuevoPedido nuevo, ClaimsPrincipal user, FirestoreDb db) =>
{
    if (nuevo.Items is null || nuevo.Items.Count == 0)
        return Results.BadRequest(new { message = "El pedido debe incluir al menos un producto." });

    var metodo = (nuevo.MetodoPago ?? "contraentrega").Trim().ToLowerInvariant();
    if (!PedidosServicio.Metodos.Contains(metodo))
        return Results.BadRequest(new { message = "Método de pago no válido." });

    var perfil = await Datos.ObtenerOCrearPerfilAsync(db, user);
    if (!string.IsNullOrWhiteSpace(nuevo.Telefono)) perfil.Telefono = nuevo.Telefono.Trim();
    if (!string.IsNullOrWhiteSpace(nuevo.Direccion)) perfil.Direccion = nuevo.Direccion.Trim();

    if (!Regex.IsMatch(perfil.Telefono, @"^[0-9+ ]{7,15}$"))
        return Results.BadRequest(new { message = "Ingresa un teléfono válido." });
    if (perfil.Direccion.Length < 5)
        return Results.BadRequest(new { message = "Ingresa la dirección de entrega." });

    try
    {
        var pedido = await PedidosServicio.CrearAsync(db, perfil, nuevo, metodo);
        await db.Collection("usuarios").Document(perfil.Id).SetAsync(perfil); // guarda teléfono y dirección para la próxima compra
        return Results.Created($"/api/pedidos/{pedido.Id}", pedido);
    }
    catch (ReglaNegocioException ex)
    {
        return Results.BadRequest(new { message = ex.Message });
    }
}).RequireAuthorization();

// El cliente cancela su pedido (solo si sigue Pendiente); el admin puede usar PATCH.
app.MapDelete("/api/pedidos/{id}", async (string id, ClaimsPrincipal user, FirestoreDb db) =>
{
    try
    {
        var pedido = await PedidosServicio.CambiarEstadoAsync(db, id, "Cancelado", Acceso.Uid(user)!, Acceso.EsAdmin(user));
        return pedido is null ? Results.NotFound(new { message = "Pedido no encontrado." }) : Results.Ok(pedido);
    }
    catch (ReglaNegocioException ex) { return Results.BadRequest(new { message = ex.Message }); }
}).RequireAuthorization();

app.MapPatch("/api/pedidos/{id}/estado", async (string id, CambioEstado cambio, ClaimsPrincipal user, FirestoreDb db) =>
{
    if (!PedidosServicio.Estados.Contains(cambio.Estado))
        return Results.BadRequest(new { message = "Estado no válido." });
    try
    {
        var pedido = await PedidosServicio.CambiarEstadoAsync(db, id, cambio.Estado, Acceso.Uid(user)!, true);
        return pedido is null ? Results.NotFound(new { message = "Pedido no encontrado." }) : Results.Ok(pedido);
    }
    catch (ReglaNegocioException ex) { return Results.BadRequest(new { message = ex.Message }); }
}).RequireAuthorization("Admin");

// =====================================================================
// ADMIN: resumen para el panel
// =====================================================================
app.MapGet("/api/admin/resumen", async (FirestoreDb db) =>
{
    var productos = Datos.Leer<Producto>(await db.Collection("productos").GetSnapshotAsync());
    var pedidos = Datos.Leer<Pedido>(await db.Collection("pedidos").GetSnapshotAsync());
    var hoy = Datos.Hoy()[..10];
    // "Venta" = pedido que no está pendiente ni cancelado.
    var ventas = pedidos.Where(p => p.Estado is "Pagado" or "Enviado" or "Entregado").ToList();

    return Results.Ok(new
    {
        totalProductos = productos.Count,
        stockBajo = productos.Where(p => p.Stock <= 5).OrderBy(p => p.Stock)
                             .Select(p => new { p.Id, p.Nombre, p.Stock }),
        pedidosPorEstado = PedidosServicio.Estados.ToDictionary(e => e, e => pedidos.Count(p => p.Estado == e)),
        ventasTotal = Math.Round(ventas.Sum(p => p.Total), 2),
        ventasHoy = Math.Round(ventas.Where(p => p.Fecha.StartsWith(hoy)).Sum(p => p.Total), 2)
    });
}).RequireAuthorization("Admin");

// Puerto: Render asigna PORT en runtime. En local se usa 5180.
var port = Environment.GetEnvironmentVariable("PORT") ?? "5180";
app.Run($"http://0.0.0.0:{port}");
