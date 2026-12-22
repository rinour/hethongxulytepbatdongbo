# Build stage
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY AsyncFileProcessing.slnx ./
COPY src/AsyncFileProcessing.Contracts/AsyncFileProcessing.Contracts.csproj src/AsyncFileProcessing.Contracts/
COPY src/AsyncFileProcessing.Client/AsyncFileProcessing.Client.csproj src/AsyncFileProcessing.Client/

RUN dotnet restore src/AsyncFileProcessing.Client/AsyncFileProcessing.Client.csproj

COPY src/AsyncFileProcessing.Contracts/ src/AsyncFileProcessing.Contracts/
COPY src/AsyncFileProcessing.Client/ src/AsyncFileProcessing.Client/

RUN dotnet publish src/AsyncFileProcessing.Client/AsyncFileProcessing.Client.csproj -c Release -o /app/publish --no-restore

# Runtime stage
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS final
WORKDIR /app
RUN apt-get update && apt-get install -y --no-install-recommends curl && rm -rf /var/lib/apt/lists/*
COPY --from=build /app/publish .

ENV ASPNETCORE_URLS=http://+:8080

EXPOSE 8080
ENTRYPOINT ["dotnet", "AsyncFileProcessing.Client.dll"]
