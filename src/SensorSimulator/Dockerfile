FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY NuGet.config .
COPY src/BuildingBlocks/BuildingBlocks.csproj src/BuildingBlocks/
COPY src/SensorSimulator/SensorSimulator.csproj src/SensorSimulator/
RUN dotnet restore src/SensorSimulator/SensorSimulator.csproj

COPY src/BuildingBlocks/ src/BuildingBlocks/
COPY src/SensorSimulator/ src/SensorSimulator/
RUN dotnet publish src/SensorSimulator/SensorSimulator.csproj -c Release -o /app/publish --no-restore

FROM mcr.microsoft.com/dotnet/runtime:10.0 AS final
WORKDIR /app
COPY --from=build /app/publish .
ENTRYPOINT ["dotnet", "SensorSimulator.dll"]
