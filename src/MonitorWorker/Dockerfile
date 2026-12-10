FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY NuGet.config .
COPY src/BuildingBlocks/BuildingBlocks.csproj src/BuildingBlocks/
COPY src/SensorData/SensorData.csproj src/SensorData/
COPY src/MonitorWorker/MonitorWorker.csproj src/MonitorWorker/
RUN dotnet restore src/MonitorWorker/MonitorWorker.csproj

COPY src/BuildingBlocks/ src/BuildingBlocks/
COPY src/SensorData/ src/SensorData/
COPY src/MonitorWorker/ src/MonitorWorker/
RUN dotnet publish src/MonitorWorker/MonitorWorker.csproj -c Release -o /app/publish --no-restore

FROM mcr.microsoft.com/dotnet/runtime:10.0 AS final
WORKDIR /app
COPY --from=build /app/publish .
ENTRYPOINT ["dotnet", "MonitorWorker.dll"]
