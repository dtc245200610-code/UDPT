FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY NuGet.config .
COPY src/BuildingBlocks/BuildingBlocks.csproj src/BuildingBlocks/
COPY src/SensorData/SensorData.csproj src/SensorData/
COPY src/SensorApi/SensorApi.csproj src/SensorApi/
RUN dotnet restore src/SensorApi/SensorApi.csproj

COPY src/BuildingBlocks/ src/BuildingBlocks/
COPY src/SensorData/ src/SensorData/
COPY src/SensorApi/ src/SensorApi/
RUN dotnet publish src/SensorApi/SensorApi.csproj -c Release -o /app/publish --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS final
WORKDIR /app
EXPOSE 8080
COPY --from=build /app/publish .
ENTRYPOINT ["dotnet", "SensorApi.dll"]
