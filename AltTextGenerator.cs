// Alt-text generation code adapted from:
// https://github.com/noblereign/ResoniteRSEPostExtensions
// Copyright (c) 2026 Noble
// MIT License

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using Elements.Core;
using FrooxEngine;

namespace ResoniteScreenshotExtensions;

public static class AltTextGenerator {
    public static string AltTextFromMetadata(PhotoMetadata metadata) {
		Slot? extendedTagSlot = metadata.Slot.FindChild("PhotoMetadata_Tags");
		List<AssetMetadata.UserInfo> validUserInfos = [.. metadata.UserInfos.Where(u => u.User.LinkedCloudId != null)];

		int userIdCount = 1 + validUserInfos.Count;
		int userIdsChecked = 0;

		string photographerName = metadata.TakenBy.Target?.UserName!;
		userIdsChecked++;

		var (article, lensType, standardType, selfieType) = metadata.CameraFOV.Value switch {
			>= 179f => ("A", "360° ", "capture", "capture"),
			> 85f => ("An", "ultra-wide ", "photo", "selfie"),
			> 65f => ("A", "wide-angle ", "photo", "selfie"),
			< 40f => ("A", "telephoto ", "shot", "portrait"),
			_ => ("A", "", "photo", "selfie")
		};

		Texture2D? asset = metadata.Slot.GetComponent<TextureExportable>()?.Texture.Target?.Asset;
		float aspectRatio = (asset != null && asset.Size.y > 0)
			? asset.Size.x / (float)asset.Size.y
			: 16f / 9f;

		float fovDeg = (metadata.CameraFOV.Value > 0f && metadata.CameraFOV.Value < 179f)
		? metadata.CameraFOV.Value
		: 70f;

		float halfFovY = fovDeg * (MathF.PI / 180f) * 0.5f;
		float tanHalfFovY = MathF.Tan(halfFovY);
		float tanHalfFovX = tanHalfFovY * aspectRatio;
		float cosHalfFovY = MathF.Cos(halfFovY);
		float cosHalfFovX = MathF.Cos(MathF.Atan(tanHalfFovX));

		string altText = $"{article} {lensType}{standardType} from Resonite, taken by {photographerName} in {ResoniteScreenshotExtensions.SanitizeText(metadata.LocationName ?? "Unknown Location")}.";

		bool transformValid = TryResolveCameraTransform(metadata, extendedTagSlot, out float3 cameraPos, out floatQ cameraRot);

		if (transformValid) {
			DynamicVariableSpace? extendedTagSpace = extendedTagSlot?.FindSpace("PhotoMetadata");

			List<(string uid, string username, float screenX, float distance)> usersData = [];
			bool isSelfie = false;
			bool is360 = metadata.Is360.Value || (metadata.CameraFOV.Value >= 179f);

			ResoniteScreenshotExtensions.Msg("Processing extended tags...");

			foreach (AssetMetadata.UserInfo userInfo in validUserInfos) {
				string uid = userInfo.User.LinkedCloudId;

				float3 userPos = userInfo.HeadPosition;
				float3 toUser = userPos - cameraPos;
				floatQ inverseCamRot = cameraRot.Inverted;
				float3 localPos = inverseCamRot * toUser;

				float distance = is360 ? localPos.Magnitude : localPos.z;

				(bool isInView, float headScale) = IsUserInView(metadata, userInfo, aspectRatio, extendedTagSlot, extendedTagSpace);

				if (isInView) {
					string username = userInfo.User.Target?.UserName!;

					if (uid == metadata.TakenBy.LinkedCloudId) {
						isSelfie = true;
					}

					float tanTheta = localPos.x / localPos.z;
					float screenX = is360 ? MathF.Atan2(localPos.x, localPos.z) / MathF.PI : (localPos.x / localPos.z) / tanHalfFovX;

					usersData.Add((uid, username, screenX, distance));
				}
				userIdsChecked++;
			}

			string JoinSegments(List<string> segments) {
				if (segments.Count == 0) return "";
				if (segments.Count == 1) return segments[0];
				if (segments.Count == 2) return $"{segments[0]} and {segments[1]}";
				return $"{string.Join(", ", segments.Take(segments.Count - 1))}, and {segments.Last()}";
			}

			string FormatPositions(List<(string uid, string username, float screenX, float distance)> users) {
				if (is360) {
					return JoinSegments([.. users.Select(u => u.username)]);
				}

				var left = users.Where(u => u.screenX < -0.3f).Select(u => u.username).ToList();
				var center = users.Where(u => u.screenX >= -0.3f && u.screenX <= 0.3f).Select(u => u.username).ToList();
				var right = users.Where(u => u.screenX > 0.3f).Select(u => u.username).ToList();

				List<string> segments = [];
				if (left.Count > 0) segments.Add($"{JoinSegments(left)} on the left");
				if (center.Count > 0) segments.Add($"{JoinSegments(center)} in the center");
				if (right.Count > 0) segments.Add($"{JoinSegments(right)} on the right");

				return JoinSegments(segments);
			}

			// if it's a solo selfie then don't bother mentioning where they are
			if (usersData.Count == 1 && usersData[0].uid == metadata.TakenBy.LinkedCloudId) {
				usersData.Clear();
			}

			if (is360) {
				usersData = [.. usersData.OrderBy(u => u.distance)];
			}

			int totalUsers = usersData.Count;
			string crowdText = totalUsers >= 5 ? $". {totalUsers} users are visible in the photo" : "";
			string baseText = $"{article} {lensType}{(isSelfie ? selfieType : standardType)} from Resonite, taken by {photographerName} in {ResoniteScreenshotExtensions.SanitizeText(metadata.LocationName ?? "Unknown Location")}{crowdText}.";

			float depthThreshold = metadata.CameraFOV.Value switch {
				>= 179f => 2.0f,
				> 85f => 2.5f,
				> 65f => 3.0f,
				< 40f => 6.0f,
				_ => 4.0f
			};

			var foregroundUsers = usersData.Where(u => u.distance < depthThreshold).ToList();
			var backgroundUsers = usersData.Where(u => u.distance >= depthThreshold).ToList();

			string subjectText = "";
			float togetherThreshold = 1f;
			string shotWord = isSelfie ? "shot" : "photo";

			int fgLimit = 6;
			int totalLimit = 10;

			if (totalUsers == 0) {
				subjectText = "";
			} else if (foregroundUsers.Count > fgLimit) {
				// theres absolutely too many people in this photo for alt text
				subjectText = $" That's too many to list everyone individually.";
			} else if (totalUsers > totalLimit) {
				// list out foreground but not background because of crowding
				if (foregroundUsers.Count > 0) {
					bool fgTogether = foregroundUsers.Count == 2 && Math.Abs(foregroundUsers[0].screenX - foregroundUsers[1].screenX) < togetherThreshold;
					string fgText = fgTogether
						? $"{foregroundUsers[0].username} and {foregroundUsers[1].username} together"
						: FormatPositions(foregroundUsers);

					subjectText = $" It features {fgText}. In the background, there's a crowd of {backgroundUsers.Count} other users.";
				} else {
					subjectText = $" In the distance, there's a crowd of {backgroundUsers.Count} users.";
				}
			} else if (foregroundUsers.Count > 0 && backgroundUsers.Count == 0) {
				// only foreground
				bool fgTogether = foregroundUsers.Count == 2 && Math.Abs(foregroundUsers[0].screenX - foregroundUsers[1].screenX) < togetherThreshold;
				subjectText = fgTogether
					? $" {foregroundUsers[0].username} and {foregroundUsers[1].username} are together in the {shotWord}."
					: $" It features {FormatPositions(foregroundUsers)}.";
			} else if (foregroundUsers.Count == 0 && backgroundUsers.Count > 0) {
				// only background
				bool bgTogether = backgroundUsers.Count == 2 && Math.Abs(backgroundUsers[0].screenX - backgroundUsers[1].screenX) < togetherThreshold;
				subjectText = bgTogether
					? $" You can see {backgroundUsers[0].username} and {backgroundUsers[1].username} in the distance together."
					: $" In the distance, you can see {FormatPositions(backgroundUsers)}.";
			} else {
				// mixed depth
				bool fgTogether = foregroundUsers.Count == 2 && Math.Abs(foregroundUsers[0].screenX - foregroundUsers[1].screenX) < togetherThreshold;
				string fgText = fgTogether
					? $"{foregroundUsers[0].username} and {foregroundUsers[1].username} together"
					: FormatPositions(foregroundUsers);

				bool bgTogether = backgroundUsers.Count == 2 && Math.Abs(backgroundUsers[0].screenX - backgroundUsers[1].screenX) < togetherThreshold;
				string bgText = bgTogether
					? $"{backgroundUsers[0].username} and {backgroundUsers[1].username} together"
					: FormatPositions(backgroundUsers);

				subjectText = is360
					? $" It features {fgText} nearby, with {bgText} further away."
					: $" It features {fgText}. In the background, you can spot {bgText}.";
			}

			altText = $"{baseText}{subjectText}";
		}

		return altText;
	}

    public static bool TryResolveCameraTransform(PhotoMetadata metadata, Slot? extendedTagSlot, out float3 camPos, out floatQ camRot)
    {
        camPos = metadata.TakenGlobalPosition.Value;
        camRot = metadata.TakenGlobalRotation.Value;

        if (camPos == float3.Zero && camRot == floatQ.Identity)
        {
            return false;
        }

        if (extendedTagSlot == null && metadata.CameraModel.Value == "MediaCaptureManager")
        {
            string? takerUid = metadata.TakenBy.LinkedCloudId;
            string? takerMid = metadata.TakenBy.LinkedMachineId;

            AssetMetadata.UserInfo? taker = metadata.UserInfos.FirstOrDefault(u =>
                !IsLikelyHeadless(metadata, u) && (
                (!string.IsNullOrEmpty(takerUid) && u.User.LinkedCloudId == takerUid) ||
                (!string.IsNullOrEmpty(takerMid) && u.User.LinkedMachineId == takerMid)));

            if (taker != null && !taker.IsInVR.Value)
            {
                float3 headPos = taker.HeadPosition.Value;
                floatQ headRot = taker.HeadOrientation.Value;

                if (headPos != float3.Zero || headRot != floatQ.Identity)
                {
                    camPos = headPos; // desktop has a bug where finger photos get placed at user root or something???
                    camRot = headRot; // when this happens, place the camera on the head... won't work for freecam, but better than nothing...
                    return true;
                }

                return false;
            }
        }

        return true;
    }

    public static bool IsLikelyHeadless(PhotoMetadata metadata, AssetMetadata.UserInfo userInfo)
    {
        return (
            userInfo.User.LinkedCloudId == metadata.LocationHost.LinkedCloudId &&
            userInfo.HeadPosition.Value == float3.Zero &&
            userInfo.HeadOrientation.Value == floatQ.Identity &&
            !userInfo.IsInVR.Value &&
            !userInfo.IsPresent
        );
    }

   	private static readonly ConditionalWeakTable<PhotoMetadata, PhotoViewCache> _viewCache = [];

    public static (bool isInView, float headScale) IsUserInView(
        PhotoMetadata metadata,
        AssetMetadata.UserInfo userInfo,
        float aspectRatio = 1.777777777777778f,
        Slot? extendedTagSlot = null,
        DynamicVariableSpace? extendedTagSpace = null)
    {
        PhotoViewCache cache = _viewCache.GetValue(
            metadata,
            m => new PhotoViewCache(m, aspectRatio, extendedTagSlot, extendedTagSpace)
        );

        if (!cache.TransformValid)
        {
            return (false, 1.0f);
        }

        string uid = userInfo.User.LinkedCloudId;

        return cache.UserResults.GetOrAdd(uid, _ =>
        {
            float3 localPos = cache.InverseCamRot * (userInfo.HeadPosition.Value - cache.CamPos);
            float distance = cache.Is360 ? localPos.Magnitude : localPos.z;

            bool isInView = !IsLikelyHeadless(metadata, userInfo) && (distance > 0.05f);
            if (!isInView)
            {
                return (false, 1.0f);
            }

            bool viewTagFound = false;
            float headScale = 1.0f;

            if (cache.ExtendedTagSlot != null && cache.ExtendedTagSpace != null)
            {
                Slot? userTagSlot = null;

                viewTagFound = cache.ExtendedTagSpace.TryReadValue<bool>($"{uid}.isInView", out isInView);
                if (!viewTagFound)
                {
                    userTagSlot ??= cache.ExtendedTagSlot.FindChild(uid);
                    if (userTagSlot != null)
                    {
                        DynamicValueVariable<bool>? isInViewComponent = userTagSlot
                            .GetComponents<DynamicValueVariable<bool>>()
                            .FirstOrDefault(v => v.VariableName.Value.Contains("isInView"));
                        if (isInViewComponent != null)
                        {
                            isInView = isInViewComponent.Value.Value;
                            viewTagFound = true;
                        }
                    }
                }

                bool scaleTagFound = cache.ExtendedTagSpace.TryReadValue<float>($"{uid}.headScale", out headScale);
                if (!scaleTagFound)
                {
                    userTagSlot ??= cache.ExtendedTagSlot.FindChild(uid);
                    if (userTagSlot != null)
                    {
                        DynamicValueVariable<float>? headScaleComponent = userTagSlot
                            .GetComponents<DynamicValueVariable<float>>()
                            .FirstOrDefault(v => v.VariableName.Value.Contains("headScale"));
                        if (headScaleComponent != null)
                        {
                            headScale = headScaleComponent.Value.Value;
                        }
                    }
                }
            }

            float actualHeadSize = 0.3f * headScale;

            if (isInView && !viewTagFound && !cache.Is360)
            {
                float maxX = (localPos.z * cache.TanHalfFovX) + (actualHeadSize / cache.CosHalfFovX);
                float maxY = (localPos.z * cache.TanHalfFovY) + (actualHeadSize / cache.CosHalfFovY);

                if (MathF.Abs(localPos.x) > maxX || MathF.Abs(localPos.y) > maxY)
                {
                    isInView = false;
                }
            }

            if (isInView && distance > 0.05f)
            {
                float viewHeightAtDepth = cache.Is360 ? MathF.PI * distance : 2f * localPos.z * cache.TanHalfFovY;
                if ((actualHeadSize / viewHeightAtDepth) < 0.015f)
                {
                    isInView = false;
                }
            }

            return (isInView, headScale);
        });
    }

   	private sealed class PhotoViewCache {
		public readonly bool TransformValid;
		public readonly bool Is360;
		public readonly float AspectRatio;
		public readonly float TanHalfFovY;
		public readonly float TanHalfFovX;
		public readonly float CosHalfFovY;
		public readonly float CosHalfFovX;
		public readonly float3 CamPos;
		public readonly floatQ InverseCamRot;
		public readonly Slot? ExtendedTagSlot;
		public readonly DynamicVariableSpace? ExtendedTagSpace;
		public readonly ConcurrentDictionary<string, (bool isInView, float headScale)> UserResults = new();

		public PhotoViewCache(PhotoMetadata metadata, float aspectRatio, Slot? extendedTagSlot, DynamicVariableSpace? extendedTagSpace) {
			TransformValid = TryResolveCameraTransform(metadata, extendedTagSlot, out float3 cameraPos, out floatQ cameraRot);
			Is360 = metadata.Is360.Value || metadata.CameraFOV.Value >= 179f;
			AspectRatio = aspectRatio;

			float fovDeg = (metadata.CameraFOV.Value > 0f && metadata.CameraFOV.Value < 179f)
				? metadata.CameraFOV.Value
				: 70f;

			float halfFovY = fovDeg * (MathF.PI / 180f) * 0.5f;
			TanHalfFovY = MathF.Tan(halfFovY);
			TanHalfFovX = TanHalfFovY * aspectRatio;
			CosHalfFovY = MathF.Cos(halfFovY);
			CosHalfFovX = MathF.Cos(MathF.Atan(TanHalfFovX));

			CamPos = cameraPos;
			InverseCamRot = cameraRot.Inverted;

			ExtendedTagSlot = extendedTagSlot ?? metadata.Slot.FindChild("PhotoMetadata_Tags");
			ExtendedTagSpace = extendedTagSpace ?? ExtendedTagSlot?.FindSpace("PhotoMetadata");
		}
	}
}
