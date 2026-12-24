using PrintLogApi.Models;

namespace PrintLogApi.IntegrationTests.Workspaces;

/// <summary>
/// Ids of one "victim" account holding one of every resource, all private, every name, title,
/// note and description carrying <see cref="Marker"/>. Any response to another account that
/// contains the marker is a leak. The public print and project belong to a second account whose
/// rows carry no marker, so the visitor tests can read them without tripping the sweep.
/// </summary>
public sealed record VictimIds(
    long UserId,
    string OAuthUserId,
    long PrinterId,
    long PrintId,
    int PrintImageId,
    long AttachmentId,
    Guid FilamentId,
    int SpoolNumber,
    Guid ProjectId,
    int ProjectImageId,
    Guid MaintenanceId,
    int PrinterImageId,
    int FilamentImageId,
    Guid ConnectionId,
    string ConnectionInstanceId,
    Guid WebhookId,
    Guid ApiKeyId,
    Guid SpoolmanConnectionId,
    Guid NotificationId,
    long PublicUserId,
    long PublicPrintId,
    Guid PublicProjectId)
{
    public const string Marker = "VICTIM-7f3a91";
}

public static class VictimFixture
{
    public static async Task<VictimIds> SeedAsync(PrintLogContext db, CancellationToken ct)
    {
        var m = VictimIds.Marker;
        var tag = Guid.NewGuid().ToString("N")[..8];
        var now = DateTime.UtcNow;

        var user = new User
        {
            OAuthUserId = $"auth0|victim-{tag}",
            DisplayName = $"{m} user",
            Email = $"{m}-{tag}@example.test",
            EmailVerified = true,
            ViewStatus = User.ProfileViewStatus.Private,
        };
        db.Users.Add(user);
        await db.SaveChangesAsync(ct);
        var u = user.Id;

        var printer = new Printer
        {
            Name = $"{m} printer",
            Make = "Prusa",
            Model = "MK4",
            Description = $"{m} printer notes",
            UserId = u,
            IsActive = true,
        };
        db.Printers.Add(printer);

        var filament = new Filament
        {
            Id = Guid.NewGuid(),
            Brand = $"{m} brand",
            DisplayName = $"{m} spool",
            ColorName = "Black",
            MaterialType = "PLA",
            MaterialCategoryNickname = "filament",
            MaterialDensityGramPerCubicCm = 1.24,
            DiameterMm = 1.75,
            InitialNominalWeightMg = 1_000_000,
            Source = Filament.SourceMeasurement.Weight,
            IsActive = true,
            Notes = $"{m} spool notes",
            StorageLocation = $"{m} shelf",
            PurchaseLocation = $"{m} store",
            SpoolNumber = 1,
            CreatedById = u,
            UpdatedById = u,
        };
        db.Filaments.Add(filament);

        var project = new Project
        {
            Id = Guid.NewGuid(),
            Name = $"{m} project",
            Description = $"{m} project notes",
            Status = Project.ProjectStatus.InProgress,
            ViewStatus = Project.ProjectViewStatus.Private,
            CreatedById = u,
            UpdatedById = u,
        };
        db.Projects.Add(project);
        await db.SaveChangesAsync(ct);

        db.PrinterFilament.Add(new PrinterFilament
        {
            PrinterId = printer.Id,
            FilamentId = filament.Id,
            LoadedDateTime = DateTimeOffset.UtcNow,
        });

        var print = new Print
        {
            Title = $"{m} print",
            Notes = $"{m} print notes",
            PrinterId = printer.Id,
            ProjectId = project.Id,
            Status = Print.PrintStatus.Success,
            ViewStatus = Print.PrintViewStatus.Private,
            StartDate = new DateTimeOffset(2026, 10, 3, 14, 0, 0, TimeSpan.Zero),
            PrintTimeInSeconds = 5400,
            FileName = $"{m}.gcode",
            CreatedById = u,
            UpdatedById = u,
            FilamentUsage =
            [
                new PrintFilament
                {
                    FilamentId = filament.Id,
                    AmountMg = 12_000,
                    Notes = $"{m} usage notes",
                    Source = PrintFilament.SourceMeasurement.Weight,
                    EstimatedSource = PrintFilament.SourceMeasurement.Weight,
                },
            ],
        };
        db.Prints.Add(print);

        var maintenance = new PrinterMaintenance
        {
            Id = Guid.NewGuid(),
            PrinterId = printer.Id,
            Date = DateTimeOffset.UtcNow.AddDays(-2),
            Category = $"{m} category",
            Description = $"{m} maintenance",
            Notes = $"{m} maintenance notes",
            CreatedById = u,
            UpdatedById = u,
        };
        db.PrinterMaintenance.Add(maintenance);
        await db.SaveChangesAsync(ct);

        var printImage = new PrintImage
        {
            PrintId = print.Id,
            File = NewFile(u, $"printimages/{tag}.jpg"),
            IsDefault = true,
            ContentType = "image/jpeg",
            CreatedById = u,
            UpdatedById = u,
        };
        var printerImage = new PrinterImage
        {
            PrinterId = printer.Id,
            File = NewFile(u, $"printerimages/{tag}.jpg"),
            IsDefault = true,
            ContentType = "image/jpeg",
            CreatedById = u,
            UpdatedById = u,
        };
        var filamentImage = new FilamentImage
        {
            FilamentId = filament.Id,
            File = NewFile(u, $"filamentimages/{tag}.jpg"),
            IsDefault = true,
            ContentType = "image/jpeg",
            CreatedById = u,
            UpdatedById = u,
        };
        var projectImage = new ProjectImage
        {
            ProjectId = project.Id,
            File = NewFile(u, $"projectimages/{tag}.jpg"),
            IsDefault = true,
            ContentType = "image/jpeg",
            CreatedById = u,
            UpdatedById = u,
        };
        var attachment = new PrintAttachment
        {
            PrintId = print.Id,
            File = NewFile(u, $"attachments/{tag}.gcode"),
            OriginalFileName = $"{m}.gcode",
            ContentType = "application/octet-stream",
            CreatedById = u,
            UpdatedById = u,
        };
        db.PrintAttachments.Add(attachment);
        db.PrintImages.Add(printImage);
        db.PrinterImages.Add(printerImage);
        db.FilamentImages.Add(filamentImage);
        db.ProjectImages.Add(projectImage);

        var instanceId = $"victim-inst-{tag}";
        var connection = new Connection
        {
            Id = Guid.NewGuid(),
            UserId = u,
            Kind = "moonraker",
            InstanceId = instanceId,
            DisplayName = $"{m} connection",
            PrinterId = printer.Id,
            CreatedDate = now,
            LastSeenAt = now,
        };
        var webhook = new WebhookSubscription
        {
            Id = Guid.NewGuid(),
            UserId = u,
            Url = $"https://example.test/{tag}",
            Description = $"{m} webhook",
            Events = WebhookEvents.PrintStarted,
            Enabled = true,
            EncryptedSecret = "not-a-real-secret",
            CreatedDate = now,
            UpdatedDate = now,
        };
        var apiKey = new UserApiKey
        {
            Id = Guid.NewGuid(),
            UserId = u,
            HashedKey = $"hash-{tag}",
            HashAlgorithm = "SHA256",
            Description = $"{m} api key",
            CreatedById = u,
            UpdatedById = u,
        };
        var spoolman = new SpoolmanConnection
        {
            Id = Guid.NewGuid(),
            UserId = u,
            PrinterId = printer.Id,
            Name = $"{m} spoolman",
            SecretHash = $"hash-{tag}",
            HashAlgorithm = "SHA256",
            CreatedDate = now,
        };
        var notification = new Notification
        {
            Id = Guid.NewGuid(),
            UserId = u,
            Type = NotificationType.PrintCompleted,
            Title = $"{m} notification",
            Message = $"{m} notification message",
            CreatedDate = now,
        };
        db.Connections.Add(connection);
        db.WebhookSubscriptions.Add(webhook);
        db.UserApiKeys.Add(apiKey);
        db.SpoolmanConnections.Add(spoolman);
        db.Notifications.Add(notification);
        await db.SaveChangesAsync(ct);

        // The public side: another account, no marker anywhere.
        var publicUser = new User
        {
            OAuthUserId = $"auth0|public-{tag}",
            DisplayName = "Public maker",
            ViewStatus = User.ProfileViewStatus.Public,
        };
        db.Users.Add(publicUser);
        await db.SaveChangesAsync(ct);
        var publicPrinter = new Printer { Name = "Public printer", UserId = publicUser.Id, IsActive = true };
        var publicProject = new Project
        {
            Id = Guid.NewGuid(),
            Name = "Public project",
            Status = Project.ProjectStatus.InProgress,
            ViewStatus = Project.ProjectViewStatus.Public,
            CreatedById = publicUser.Id,
            UpdatedById = publicUser.Id,
        };
        db.Printers.Add(publicPrinter);
        db.Projects.Add(publicProject);
        await db.SaveChangesAsync(ct);
        var publicPrint = new Print
        {
            Title = "Public benchy",
            PrinterId = publicPrinter.Id,
            Status = Print.PrintStatus.Success,
            ViewStatus = Print.PrintViewStatus.Public,
            StartDate = DateTimeOffset.UtcNow.AddDays(-1),
            CreatedById = publicUser.Id,
            UpdatedById = publicUser.Id,
            ProjectId = publicProject.Id,
        };
        db.Prints.Add(publicPrint);
        await db.SaveChangesAsync(ct);

        return new VictimIds(
            u, user.OAuthUserId, printer.Id, print.Id, printImage.Id, attachment.Id, filament.Id, 1, project.Id, projectImage.Id,
            maintenance.Id, printerImage.Id, filamentImage.Id, connection.Id, instanceId, webhook.Id, apiKey.Id,
            spoolman.Id, notification.Id, publicUser.Id, publicPrint.Id, publicProject.Id);
    }

    private static Models.File NewFile(long userId, string path) => new()
    {
        Id = Guid.NewGuid(),
        Path = path,
        Size = 1024,
        CreatedById = userId,
        UpdatedById = userId,
    };
}
