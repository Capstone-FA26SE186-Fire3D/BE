using Fire3D.Application.Authentication;
using Fire3D.Domain.Entities;
using MediatR;

namespace Fire3D.Application.Buildings.Commands.CreateBuilding;

internal sealed class CreateBuildingCommandHandler(IBuildingStore store, IAuthStore accounts, TimeProvider clock)
    : IRequestHandler<CreateBuildingCommand, AuthResult<BuildingResponse>>
{
    public async Task<AuthResult<BuildingResponse>> Handle(CreateBuildingCommand command, CancellationToken ct)
    {
        if (!BuildingCommandKey.IsValid(command.IdempotencyKey))
            return AuthResult<BuildingResponse>.Fail("IDEMPOTENCY_KEY_REQUIRED", "Idempotency-Key must contain 1–128 printable non-whitespace characters.", 400,
                new Dictionary<string, string[]> { ["idempotencyKey"] = ["Send a new Idempotency-Key for each Building you create."] });
        var request = command.Request;
        var name = request.Name?.Trim();

        var errors = BuildingValidation.Validate(name, request.BuildingType, request.TotalFloors, request.Location, request.Contact);
        BuildingFacility.Validate(errors, request.FloorAreaSquareMeters, request.FacilityHeadName, request.FacilityHeadPhone, request.OnSiteForce, request.EmergencyContacts);
        var actor = await accounts.FindUserAsync(command.ActorId, ct);
        var alias = command.OrganizationId == Guid.Empty ? null : command.OrganizationId;
        if (request.OrganizationId == Guid.Empty || (request.OrganizationId.HasValue && alias.HasValue && request.OrganizationId != alias))
            errors["organizationId"] = ["Body and query organizationId must identify the same non-empty organization."];
        var organizationId = request.OrganizationId ?? alias ?? actor?.OrganizationId;
        if (actor?.Role == Fire3D.Domain.Enums.UserRole.PlatformAdmin && !organizationId.HasValue)
            errors["organizationId"] = ["PlatformAdmin must select organizationId in the request body."];
        if (errors.Count > 0)
            return AuthResult<BuildingResponse>.Fail("VALIDATION_ERROR", "Building validation failed.", 400, errors);
        if (!organizationId.HasValue || !await BuildingAuthorization.CanMutateAsync(accounts, command.ActorId, organizationId.Value, ct))
            return AuthResult<BuildingResponse>.Fail("FORBIDDEN", "An active organization scope is required.", 403);
        var now = BuildingEtag.Next(clock.GetUtcNow().UtcDateTime, null);
        var buildingId = Guid.NewGuid();
        
        var building = new Building
        {
            Id = buildingId,
            OrganizationId = organizationId.Value,
            Name = name!,
            BuildingType = request.BuildingType?.Trim(),
            TotalFloors = request.TotalFloors,
            IsActive = true,
            CreatedBy = command.ActorId,
            CreatedAt = now,
            UpdatedAt = now
        };
        BuildingFacility.Apply(building, request.FloorAreaSquareMeters, request.FacilityHeadName, request.FacilityHeadPhone, request.OnSiteForce, request.EmergencyContacts);

        BuildingLocation? location = null;
        if (request.Location != null)
        {
            location = new BuildingLocation
            {
                Id = Guid.NewGuid(),
                BuildingId = buildingId,
                Address = request.Location.Address?.Trim(),
                City = request.Location.City?.Trim(),
                District = request.Location.District?.Trim(),
                ProvinceCode = request.Location.ProvinceCode,
                WardCode = request.Location.WardCode,
                Latitude = request.Location.Latitude,
                Longitude = request.Location.Longitude,
                Geojson = request.Location.Geojson,
                CreatedAt = now,
                UpdatedAt = now
            };
        }

        BuildingContact? contact = null;
        if (request.Contact != null)
        {
            contact = new BuildingContact
            {
                Id = Guid.NewGuid(),
                BuildingId = buildingId,
                ContactName = request.Contact.ContactName?.Trim() ?? string.Empty,
                ContactRole = request.Contact.ContactRole?.Trim(),
                Phone = request.Contact.Phone?.Trim(),
                Email = request.Contact.Email?.Trim(),
                IsPrimary = request.Contact.IsPrimary,
                CreatedAt = now,
                UpdatedAt = now
            };
        }

        var (outcome, storedId) = await store.CreateBuildingOnceAsync(building, location, contact, command.ActorId, now,
            command.IdempotencyKey!, BuildingCommandKey.Hash(organizationId.Value, request), ct);
        if (outcome == BuildingWriteOutcome.CategoryInactive) return AuthResult<BuildingResponse>.Fail("VALIDATION_ERROR", "Choose an active building category.", 400, new Dictionary<string, string[]> { ["buildingType"] = ["This building category is inactive."] });
        if (outcome == BuildingWriteOutcome.KeyConflict)
            return AuthResult<BuildingResponse>.Fail("IDEMPOTENCY_KEY_CONFLICT", "This Idempotency-Key was already used to create a different Building.", 409);
        if (outcome == BuildingWriteOutcome.Rejected)
            return AuthResult<BuildingResponse>.Fail("BUILDING_MUTATION_FAILED", "Building could not be created.", 409);
        if (outcome == BuildingWriteOutcome.Replayed)
        {
            // Same actor, key and input: answer with the Building the first request created, in its current state.
            var stored = await store.FindBuildingAsync(storedId, organizationId.Value, ct);
            return stored is null
                ? AuthResult<BuildingResponse>.Fail("NOT_FOUND", "Building not found.", 404)
                : AuthResult<BuildingResponse>.Ok(BuildingMapping.ToResponse(stored));
        }

        BuildingLocationResponse? locationResponse = location != null ? new BuildingLocationResponse(location.Id, location.Address, location.City, location.District, location.Latitude, location.Longitude, location.Geojson, location.ProvinceCode, location.WardCode) : null;
        BuildingContactResponse? contactResponse = contact != null ? new BuildingContactResponse(contact.Id, contact.ContactName, contact.ContactRole, contact.Phone, contact.Email, contact.IsPrimary) : null;

        var response = BuildingMapping.ToResponse(building) with { Location = locationResponse, Contact = contactResponse };
        return AuthResult<BuildingResponse>.Ok(response);
    }
}
