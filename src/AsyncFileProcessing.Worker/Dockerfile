# Build stage
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY AsyncFileProcessing.slnx ./
COPY src/AsyncFileProcessing.Contracts/AsyncFileProcessing.Contracts.csproj src/AsyncFileProcessing.Contracts/
COPY src/AsyncFileProcessing.Infrastructure/AsyncFileProcessing.Infrastructure.csproj src/AsyncFileProcessing.Infrastructure/
COPY src/AsyncFileProcessing.Worker/AsyncFileProcessing.Worker.csproj src/AsyncFileProcessing.Worker/

RUN dotnet restore src/AsyncFileProcessing.Worker/AsyncFileProcessing.Worker.csproj

COPY src/AsyncFileProcessing.Contracts/ src/AsyncFileProcessing.Contracts/
COPY src/AsyncFileProcessing.Infrastructure/ src/AsyncFileProcessing.Infrastructure/
COPY src/AsyncFileProcessing.Worker/ src/AsyncFileProcessing.Worker/

RUN dotnet publish src/AsyncFileProcessing.Worker/AsyncFileProcessing.Worker.csproj -c Release -o /app/publish --no-restore

# Runtime stage
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS final
WORKDIR /app
RUN apt-get update && apt-get install -y --no-install-recommends curl && rm -rf /var/lib/apt/lists/*
COPY --from=build /app/publish .

ENV ASPNETCORE_URLS=http://+:8080
ENV Storage__RootPath=/data/storage
RUN mkdir -p /data/storage/uploads /data/storage/results

EXPOSE 8080
ENTRYPOINT ["dotnet", "AsyncFileProcessing.Worker.dll"]
