var builder = WebApplication.CreateBuilder(args);
var app = builder.Build();
app.MapGet("/", () => "NotificationService");
app.Run();

public partial class Program;
