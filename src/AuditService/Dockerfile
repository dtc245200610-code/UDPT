FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY NuGet.config .
COPY src/BuildingBlocks/BuildingBlocks.csproj src/BuildingBlocks/
COPY src/AuditService/AuditService.csproj src/AuditService/
RUN dotnet restore src/AuditService/AuditService.csproj

COPY src/BuildingBlocks/ src/BuildingBlocks/
COPY src/AuditService/ src/AuditService/
RUN dotnet publish src/AuditService/AuditService.csproj -c Release -o /app/publish --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS final
WORKDIR /app
EXPOSE 8080
COPY --from=build /app/publish .
ENTRYPOINT ["dotnet", "AuditService.dll"]
