FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY NuGet.config .
COPY src/BuildingBlocks/BuildingBlocks.csproj src/BuildingBlocks/
COPY src/DashboardWeb/DashboardWeb.csproj src/DashboardWeb/
RUN dotnet restore src/DashboardWeb/DashboardWeb.csproj

COPY src/BuildingBlocks/ src/BuildingBlocks/
COPY src/DashboardWeb/ src/DashboardWeb/
RUN dotnet publish src/DashboardWeb/DashboardWeb.csproj -c Release -o /app/publish --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS final
WORKDIR /app
EXPOSE 8080
COPY --from=build /app/publish .
ENTRYPOINT ["dotnet", "DashboardWeb.dll"]
