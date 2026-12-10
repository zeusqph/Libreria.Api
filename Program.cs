
using System.Globalization;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;

using Amazon;
using Amazon.S3;
using Amazon.S3.Model;

using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;

var b = WebApplication.CreateBuilder(args);

var cfg = b.Configuration;

var key = new SymmetricSecurityKey(
    Encoding.UTF8.GetBytes(cfg["Jwt:Key"]!)
);

// ==========================================
// DATABASE
// ==========================================

b.Services.AddDbContext<Db>(o =>
{
    var provider = cfg["Database:Provider"];
    var connectionString = cfg.GetConnectionString("Default");

    if (provider == "MySql")
    {
        o.UseMySql(
            connectionString,
            new MySqlServerVersion(new Version(8, 4, 0))
        );
    }
    else if (provider == "Postgres")
    {
        o.UseNpgsql(connectionString);
    }
    else
    {
        o.UseSqlite(connectionString);
    }
});

// ==========================================
// JWT AUTHENTICATION
// ==========================================

b.Services
    .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(o =>
    {
        o.TokenValidationParameters = new()
        {
            IssuerSigningKey = key,
            ValidateIssuer = false,
            ValidateAudience = false
        };
    });

b.Services.AddAuthorization();

// ==========================================
// CORS
// ==========================================

b.Services.AddCors(options =>
{
    options.AddPolicy("FrontendPolicy", policy =>
    {
        policy
            .WithOrigins(
                "http://localhost:4200",
                "https://milibreria-front.vercel.app",
                "https://milibreria-front-1zkn1r762-zeushqp-6729.vercel.app"
            )
            .AllowAnyHeader()
            .AllowAnyMethod();
    });
});

// ==========================================
// STORAGE
// ==========================================

if (cfg["Storage:Provider"] == "S3")
{
    b.Services.AddSingleton<IStorage, S3Storage>();
}
else
{
    b.Services.AddSingleton<IStorage, LocalStorage>();
}

// ==========================================
// BUILD APPLICATION
// ==========================================

var app = b.Build();

// ==========================================
// DATABASE MIGRATIONS AND ADMIN SEED
// ==========================================

using (var s = app.Services.CreateScope())
{
    var db = s.ServiceProvider.GetRequiredService<Db>();

    db.Database.Migrate();

    if (!db.Users.Any(u => u.Email == "admin@libreria.com"))
    {
        db.Users.Add(new User
        {
            Name = "Administrador",
            Email = "admin@libreria.com",
            Role = "Admin",
            PasswordHash = BCrypt.Net.BCrypt.HashPassword("Admin123*")
        });

        db.SaveChanges();
    }
}

// ==========================================
// MIDDLEWARE
// ==========================================

app.UseStaticFiles();

app.UseRouting();

app.UseCors("FrontendPolicy");

app.UseAuthentication();

app.UseAuthorization();

// ==========================================
// JWT TOKEN
// ==========================================

string Token(User u) =>
    new JwtSecurityTokenHandler().WriteToken(
        new JwtSecurityToken(
            claims: new[]
            {
                new Claim(ClaimTypes.Name, u.Name),
                new Claim(ClaimTypes.Role, u.Role)
            },
            expires: DateTime.UtcNow.AddHours(8),
            signingCredentials: new SigningCredentials(
                key,
                SecurityAlgorithms.HmacSha256
            )
        )
    );

// ==========================================
// AUTHENTICATION ENDPOINTS
// ==========================================

// REGISTER

app.MapPost("/api/auth/register", async (Reg r, Db db) =>
{
    if (await db.Users.AnyAsync(u => u.Email == r.Email))
    {
        return Results.BadRequest("El correo ya está registrado");
    }

    var u = new User
    {
        Name = r.Name,
        Email = r.Email,
        Role = "Cliente",
        PasswordHash = BCrypt.Net.BCrypt.HashPassword(r.Password)
    };

    db.Users.Add(u);

    await db.SaveChangesAsync();

    return Results.Ok(new
    {
        token = Token(u),
        name = u.Name,
        role = u.Role
    });
});

// LOGIN

app.MapPost("/api/auth/login", async (Login l, Db db) =>
{
    var u = await db.Users.FirstOrDefaultAsync(x => x.Email == l.Email);

    if (u == null || !BCrypt.Net.BCrypt.Verify(l.Password, u.PasswordHash))
    {
        return Results.BadRequest("Credenciales incorrectas");
    }

    return Results.Ok(new
    {
        token = Token(u),
        name = u.Name,
        role = u.Role
    });
});

// ==========================================
// BOOKS
// ==========================================

// GET BOOKS

app.MapGet("/api/books", async (Db db) =>
    await db.Books.OrderBy(x => x.Title).ToListAsync()
).RequireAuthorization();

// FILL BOOK DATA

async Task Fill(Book bk, HttpRequest r, IStorage st)
{
    var f = await r.ReadFormAsync();

    bk.Title = f["title"];
    bk.Author = f["author"];
    bk.Description = f["description"];

    bk.Price = decimal.Parse(
        f["price"],
        CultureInfo.InvariantCulture
    );

    bk.Stock = int.Parse(f["stock"]);

    if (f.Files.Count > 0)
    {
        var file = f.Files[0];

        Console.WriteLine($"Archivo recibido: {file.FileName}");
        Console.WriteLine($"Tamaño: {file.Length}");

        bk.ImageUrl = await st.Save(file);

        Console.WriteLine($"Imagen guardada en: {bk.ImageUrl}");
    }
    else
    {
        Console.WriteLine("No se recibió ningún archivo.");
    }
}

// CREATE BOOK

app.MapPost("/api/books", async (HttpRequest r, Db db, IStorage st) =>
{
    var bk = new Book();

    await Fill(bk, r, st);

    db.Books.Add(bk);

    await db.SaveChangesAsync();

    return Results.Ok(bk);

}).RequireAuthorization(p => p.RequireRole("Admin"));

// UPDATE BOOK

app.MapPut("/api/books/{id:int}", async (int id, HttpRequest r, Db db, IStorage st) =>
{
    var bk = await db.Books.FindAsync(id);

    if (bk == null)
    {
        return Results.NotFound();
    }

    await Fill(bk, r, st);

    await db.SaveChangesAsync();

    return Results.Ok(bk);

}).RequireAuthorization(p => p.RequireRole("Admin"));

// DELETE BOOK

app.MapDelete("/api/books/{id:int}", async (int id, Db db) =>
{
    var bk = await db.Books.FindAsync(id);

    if (bk == null)
    {
        return Results.NotFound();
    }

    db.Books.Remove(bk);

    await db.SaveChangesAsync();

    return Results.NoContent();

}).RequireAuthorization(p => p.RequireRole("Admin"));

// ==========================================
// CHECKOUT
// ==========================================

app.MapPost("/api/checkout", async (List<Item> items, Db db) =>
{
    foreach (var i in items)
    {
        var bk = await db.Books.FindAsync(i.Id);

        if (bk == null || bk.Stock < i.Qty)
        {
            return Results.BadRequest($"Stock insuficiente: {bk?.Title}");
        }

        bk.Stock -= i.Qty;
    }

    await db.SaveChangesAsync();

    return Results.Ok();

}).RequireAuthorization();

// ==========================================
// RUN APPLICATION
// ==========================================

app.Run();

// ==========================================
// RECORDS
// ==========================================

record Reg(string Name, string Email, string Password);

record Login(string Email, string Password);

record Item(int Id, int Qty);

// ==========================================
// ENTITIES
// ==========================================

class User
{
    public int Id { get; set; }

    public string Name { get; set; } = "";

    public string Email { get; set; } = "";

    public string PasswordHash { get; set; } = "";

    public string Role { get; set; } = "Cliente";
}

class Book
{
    public int Id { get; set; }

    public string Title { get; set; } = "";

    public string Author { get; set; } = "";

    public string Description { get; set; } = "";

    public decimal Price { get; set; }

    public int Stock { get; set; }

    public string? ImageUrl { get; set; }
}

// ==========================================
// DATABASE CONTEXT
// ==========================================

class Db(DbContextOptions<Db> o) : DbContext(o)
{
    public DbSet<User> Users => Set<User>();

    public DbSet<Book> Books => Set<Book>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Book>()
            .Property(b => b.Price)
            .HasPrecision(10, 2);
    }
}

// ==========================================
// STORAGE INTERFACE
// ==========================================

interface IStorage
{
    Task<string> Save(IFormFile f);
}

// ==========================================
// LOCAL STORAGE
// ==========================================

class LocalStorage(IWebHostEnvironment env) : IStorage
{
    public async Task<string> Save(IFormFile f)
    {
        var root = env.WebRootPath ?? Path.Combine(env.ContentRootPath, "wwwroot");
        var dir = Path.Combine(root, "uploads");

        Directory.CreateDirectory(dir);

        var name = $"{Guid.NewGuid()}{Path.GetExtension(f.FileName)}";

        using var fs = File.Create(Path.Combine(dir, name));
        await f.CopyToAsync(fs);

        return $"/uploads/{name}";
    }
}

// ==========================================
// AWS S3 STORAGE
// ==========================================

class S3Storage(IConfiguration c) : IStorage
{
    public async Task<string> Save(IFormFile f)
    {
        var bucket = c["Storage:Bucket"]!;
        var region = c["Storage:Region"]!;

        using var s3 = new AmazonS3Client(
            RegionEndpoint.GetBySystemName(region)
        );

        var key = $"libros/{Guid.NewGuid()}{Path.GetExtension(f.FileName)}";

        using var st = f.OpenReadStream();

        await s3.PutObjectAsync(new PutObjectRequest
        {
            BucketName = bucket,
            Key = key,
            InputStream = st,
            ContentType = f.ContentType
        });

        return $"https://{bucket}.s3.{region}.amazonaws.com/{key}";
    }
}
