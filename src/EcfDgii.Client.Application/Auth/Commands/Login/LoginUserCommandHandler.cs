using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using MediatR;
using EcfDgii.Client.Application.Auth.Common;
using EcfDgii.Client.Application.Common.Interfaces;
using EcfDgii.Client.Domain.Interfaces;
using EcfDgii.Client.Shared.Common;

namespace EcfDgii.Client.Application.Auth.Commands.Login
{
    public class LoginUserCommandHandler : IRequestHandler<LoginUserCommand, Result<AuthResponseDto>>
    {
        private const int MaxFailedAttempts = 5;
        private static readonly TimeSpan LockoutDuration = TimeSpan.FromMinutes(15);
        private static readonly ConcurrentDictionary<string, (int FailedCount, DateTimeOffset? LockedUntilUtc)> LockoutState = new(StringComparer.OrdinalIgnoreCase);

        private readonly IUserRepository _userRepository;
        private readonly IPasswordHasher _passwordHasher;
        private readonly ITokenService _tokenService;

        public LoginUserCommandHandler(
            IUserRepository userRepository,
            IPasswordHasher passwordHasher,
            ITokenService tokenService)
        {
            _userRepository = userRepository;
            _passwordHasher = passwordHasher;
            _tokenService = tokenService;
        }

        public async Task<Result<AuthResponseDto>> Handle(LoginUserCommand request, CancellationToken cancellationToken)
        {
            var normalizedUsername = (request.Username ?? string.Empty).Trim();
            var now = DateTimeOffset.UtcNow;

            if (!string.IsNullOrEmpty(normalizedUsername) &&
                LockoutState.TryGetValue(normalizedUsername, out var state) &&
                state.LockedUntilUtc.HasValue &&
                state.LockedUntilUtc.Value > now)
            {
                return Result<AuthResponseDto>.Failure("Invalid username or password.");
            }

            var user = await _userRepository.GetByUsernameAsync(normalizedUsername, cancellationToken);
            if (user == null)
            {
                RegisterFailedAttempt(normalizedUsername, now);
                return Result<AuthResponseDto>.Failure("Invalid username or password.");
            }

            var isPasswordValid = _passwordHasher.VerifyPassword(request.Password, user.PasswordHash);
            if (!isPasswordValid)
            {
                RegisterFailedAttempt(normalizedUsername, now);
                return Result<AuthResponseDto>.Failure("Invalid username or password.");
            }

            LockoutState.TryRemove(normalizedUsername, out _);

            var token = _tokenService.GenerateToken(user);

            var response = new AuthResponseDto
            {
                Username = user.Username,
                Role = user.Role,
                Token = token
            };

            return Result<AuthResponseDto>.Success(response);
        }

        private static void RegisterFailedAttempt(string username, DateTimeOffset now)
        {
            if (string.IsNullOrEmpty(username)) return;

            LockoutState.AddOrUpdate(
                username,
                _ => (1, null),
                (_, current) =>
                {
                    if (current.LockedUntilUtc.HasValue && current.LockedUntilUtc.Value <= now)
                    {
                        return (1, null);
                    }
                    var nextCount = current.FailedCount + 1;
                    return nextCount >= MaxFailedAttempts
                        ? (nextCount, now.Add(LockoutDuration))
                        : (nextCount, null);
                });
        }
    }
}
