using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using XtraPOS.Api.Data;
using XtraPOS.Api.Security;
using XtraPOS.Api.Setup;

namespace XtraPOS.Api.Devices;

public sealed class DeviceService(BranchDbContext db)
{
    public async Task<DeviceRegistrationResponse?> GetCurrentAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        var device = await AuthenticateAsync(request, cancellationToken);
        if (device is null)
        {
            return null;
        }

        return ToProfile(device);
    }

    public async Task<bool> HeartbeatAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        var device = await AuthenticateAsync(request, cancellationToken);
        if (device is null)
        {
            return false;
        }

        var now = UtcNowSeconds();
        device.LastSeenAt = now;
        device.UpdatedAt = now;
        await db.SaveChangesAsync(cancellationToken);
        return true;
    }

    public async Task<DeviceAccess> EvaluateAccessAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(request.Headers["X-Device-Id"], out var deviceId))
        {
            return new DeviceAccess(null, DeviceAccessProblem.NotRegistered);
        }

        var token = request.Headers["X-Device-Token"].ToString();
        if (string.IsNullOrWhiteSpace(token))
        {
            return new DeviceAccess(null, DeviceAccessProblem.NotRegistered);
        }

        var device = await db.Devices
            .Include(item => item.Branch)
            .ThenInclude(item => item.Business)
            .Include(item => item.Station)
            .SingleOrDefaultAsync(item => item.DeviceId == deviceId, cancellationToken);

        if (device is null || !DeviceTokenService.Matches(device.DeviceTokenHash, token))
        {
            return new DeviceAccess(null, DeviceAccessProblem.NotRegistered);
        }

        if (device.RevokedAt is not null)
        {
            return new DeviceAccess(device, DeviceAccessProblem.Revoked);
        }

        if (!device.IsActive)
        {
            return new DeviceAccess(device, DeviceAccessProblem.Inactive);
        }

        if (!device.Branch.IsActive)
        {
            return new DeviceAccess(device, DeviceAccessProblem.InactiveBranch);
        }

        if (device.StationId is not null && (device.Station is null || !device.Station.IsActive))
        {
            return new DeviceAccess(device, DeviceAccessProblem.InactiveStation);
        }

        return new DeviceAccess(device, DeviceAccessProblem.None);
    }

    /// <summary>
    /// «أجهزة الشركة» في شاشة الترخيص: المدير أوقف نقطة هذا الجهاز على المركز (Status Stopped)، فلا يدخل عليه أحد
    /// حتى يعيد المدير تشغيله. يُقرأ من نسخة سجل النقاط في قاعدة الفرع (تُسحب من المركز كل دقيقتين)، فيعمل بلا إنترنت أيضاً.
    /// الجهاز نفسه يبقى مربوطاً (لا تُمسح بياناته ولا إعداده).
    /// </summary>
    public async Task<bool> IsStoppedByAdminAsync(Device device, CancellationToken cancellationToken)
    {
        if (device.Station is not { } station || station.StationNumber <= 0)
        {
            return false;
        }

        var connection = db.Database.GetDbConnection();
        var opened = connection.State != System.Data.ConnectionState.Open;
        if (opened)
        {
            await connection.OpenAsync(cancellationToken);
        }

        try
        {
            await using var command = connection.CreateCommand();
            command.Transaction = db.Database.CurrentTransaction?.GetDbTransaction();
            command.CommandText =
                """
                IF OBJECT_ID(N'dbo.CentralPosReplica', N'U') IS NULL
                    SELECT 0;
                ELSE
                    SELECT COUNT(*) FROM dbo.CentralPosReplica
                    WHERE PosNumber = @number AND BranchID = @branch AND Status = N'Stopped';
                """;
            var number = command.CreateParameter();
            number.ParameterName = "@number";
            number.Value = station.StationNumber;
            command.Parameters.Add(number);
            var branch = command.CreateParameter();
            branch.ParameterName = "@branch";
            branch.Value = device.BranchId;
            command.Parameters.Add(branch);
            return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken)) > 0;
        }
        finally
        {
            if (opened)
            {
                await connection.CloseAsync();
            }
        }
    }

    private async Task<Device?> AuthenticateAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(request.Headers["X-Device-Id"], out var deviceId))
        {
            return null;
        }

        var token = request.Headers["X-Device-Token"].ToString();
        if (string.IsNullOrWhiteSpace(token))
        {
            return null;
        }

        var device = await db.Devices
            .Include(item => item.Branch)
            .ThenInclude(item => item.Business)
            .Include(item => item.Station)
            .SingleOrDefaultAsync(
                item => item.DeviceId == deviceId && item.IsActive && item.RevokedAt == null,
                cancellationToken);

        if (device is null || !DeviceTokenService.Matches(device.DeviceTokenHash, token))
        {
            return null;
        }

        return device;
    }

    public async Task<int> CurrentStationNumberAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        var device = await AuthenticateAsync(request, cancellationToken);
        return device?.Station?.StationNumber ?? 0;
    }

    /// <summary>«إعادة تسمية الجهاز»: هل تحمل محطة فعّالة أخرى في فرع هذا الجهاز (قاعدته المحلية) الاسم نفسه؟</summary>
    public async Task<bool> LocalNameTakenAsync(HttpRequest request, string name, CancellationToken cancellationToken)
    {
        var device = await AuthenticateAsync(request, cancellationToken);
        if (device is null)
        {
            return false;
        }

        var names = await db.PosStations
            .Where(station => station.BranchId == device.BranchId && station.IsActive && station.StationId != device.StationId)
            .Select(station => station.StationName)
            .ToListAsync(cancellationToken);
        return names.Any(other => string.Equals(other.Trim(), name.Trim(), StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>يحفظ الاسم الجديد لهذا الجهاز ومحطته في القاعدة المحلية (ما يظهر في رأس الشاشات وعلى الفواتير).</summary>
    public async Task<bool> RenameCurrentLocalAsync(HttpRequest request, string name, CancellationToken cancellationToken)
    {
        var device = await AuthenticateAsync(request, cancellationToken);
        if (device is null)
        {
            return false;
        }

        var now = UtcNowSeconds();
        device.DeviceName = name;
        device.UpdatedAt = now;
        if (device.Station is not null)
        {
            device.Station.StationName = name;
            device.Station.UpdatedAt = now;
        }

        await db.SaveChangesAsync(cancellationToken);
        return true;
    }

    public async Task<bool> RevokeCurrentAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        var device = await AuthenticateAsync(request, cancellationToken);
        if (device is null)
        {
            return false;
        }

        var now = UtcNowSeconds();
        device.RevokedAt = now;
        device.UpdatedAt = now;
        await db.SaveChangesAsync(cancellationToken);
        return true;
    }

    public static DeviceRegistrationResponse ToProfile(Device device)
    {
        return new DeviceRegistrationResponse
        {
            DeviceId = device.DeviceId,
            BusinessId = device.Branch.BusinessId,
            BranchId = device.BranchId,
            StationId = device.StationId ?? Guid.Empty,
            DeviceName = device.DeviceName,
            DeviceType = device.DeviceType,
            RegisteredAt = device.RegisteredAt,
            BusinessName = device.Branch.Business.BusinessName,
            BusinessDisplayName = device.Branch.Business.BusinessDisplayName,
            BranchName = device.Branch.BranchName,
            BranchCode = device.Branch.BranchCode,
            BranchType = device.Branch.BranchType,
            StationName = device.Station?.StationName ?? "",
            StationNumber = device.Station?.StationNumber ?? 0,
        };
    }

    private static DateTime UtcNowSeconds()
    {
        var now = DateTime.UtcNow;
        return new DateTime(now.Ticks - (now.Ticks % TimeSpan.TicksPerSecond), DateTimeKind.Utc);
    }
}

public enum DeviceAccessProblem
{
    None,
    NotRegistered,
    Inactive,
    Revoked,
    InactiveBranch,
    InactiveStation,
}

public sealed record DeviceAccess(Device? Device, DeviceAccessProblem Problem);
