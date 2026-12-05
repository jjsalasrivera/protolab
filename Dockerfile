FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY ProtocolLab.sln ./
COPY src/ProtocolLab.Api/ProtocolLab.Api.csproj src/ProtocolLab.Api/
RUN dotnet restore src/ProtocolLab.Api/ProtocolLab.Api.csproj
COPY . .
RUN dotnet publish src/ProtocolLab.Api/ProtocolLab.Api.csproj -c Release -o /app/publish /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
ENV ASPNETCORE_URLS=http://0.0.0.0:8080
COPY --from=build /app/publish .
COPY config/docker.yaml /app/config/docker.yaml
EXPOSE 8080 15020 2404
ENTRYPOINT ["dotnet", "ProtocolLab.Api.dll"]
