using System.Collections;
using UnityEngine;

[RequireComponent(typeof(Camera))]
public class SmoothCamera25D : MonoBehaviour
{
    [Header("Цель и положение")]
    [SerializeField] private Transform target;
    [SerializeField] private Vector3 offset = new Vector3(0f, 4f, -8f);
    [SerializeField] private Vector3 cameraRotation = new Vector3(20f, 0f, 0f);

    [Header("Плавность полёта (Чем больше — тем сильнее 'плывёт')")]
    [SerializeField] private float smoothTime = 0.25f;

    [Header("Упреждение взгляда по оси X")]
    [SerializeField] private float lookAheadDistance = 1.2f;
    [SerializeField] private float lookAheadSmooth = 0.3f;

    [Header("Зум (Ходьба / Кино-диалог)")]
    [SerializeField] private float defaultOrthoSize = 5f;
    [SerializeField] private float zoomSmoothTime = 0.35f;

    private Camera cam;
    private Vector3 currentVelocity;
    private float currentLookAheadX;
    private float lookAheadVelocity;
    private float lastTargetX;

    private float targetOrthoSize;
    private float orthoVelocity;
    private Transform dialogueSpeaker;
    private bool isDialogueMode;

    private Vector3 shakeOffset;

    private void Awake()
    {
        cam = GetComponent<Camera>();
        cam.orthographic = true;
        targetOrthoSize = defaultOrthoSize;
        cam.orthographicSize = defaultOrthoSize;
        transform.rotation = Quaternion.Euler(cameraRotation);

        if (target != null)
            lastTargetX = target.position.x;
    }

    private void LateUpdate()
    {
        Transform activeTarget = (isDialogueMode && dialogueSpeaker != null) ? dialogueSpeaker : target;
        if (activeTarget == null) return;

        // 1. Считаем упреждение взгляда (только в режиме обычной ходьбы)
        float targetLookAhead = 0f;
        if (!isDialogueMode)
        {
            float deltaX = activeTarget.position.x - lastTargetX;
            if (Mathf.Abs(deltaX) > 0.001f)
            {
                targetLookAhead = Mathf.Sign(deltaX) * lookAheadDistance;
            }
            lastTargetX = activeTarget.position.x;
        }

        currentLookAheadX = Mathf.SmoothDamp(currentLookAheadX, targetLookAhead, ref lookAheadVelocity, lookAheadSmooth);

        // 2. Плавное "плавающее" движение за целью по X, Y и Z
        Vector3 desiredPosition = activeTarget.position + offset + new Vector3(currentLookAheadX, 0f, 0f);
        Vector3 smoothedPosition = Vector3.SmoothDamp(transform.position - shakeOffset, desiredPosition, ref currentVelocity, smoothTime);

        transform.position = smoothedPosition + shakeOffset;

        // 3. Плавный зум для кино-режима
        cam.orthographicSize = Mathf.SmoothDamp(cam.orthographicSize, targetOrthoSize, ref orthoVelocity, zoomSmoothTime);
    }

    // Вызывается ИИ-Постановщиком при начале или конце диалога
    public void SetDialogueMode(bool active, Transform speaker = null, float zoomSize = 2.8f)
    {
        isDialogueMode = active;
        dialogueSpeaker = speaker;
        targetOrthoSize = active ? zoomSize : defaultOrthoSize;
    }

    // Вызывается при скримерах, глитче или разрыве сюжетной линии
    public void ShakeCamera(float duration = 0.4f, float magnitude = 0.25f)
    {
        StopAllCoroutines();
        StartCoroutine(ShakeRoutine(duration, magnitude));
    }

    private IEnumerator ShakeRoutine(float duration, float magnitude)
    {
        float elapsed = 0f;
        while (elapsed < duration)
        {
            float x = Random.Range(-1f, 1f) * magnitude;
            float y = Random.Range(-1f, 1f) * magnitude;
            shakeOffset = new Vector3(x, y, 0f);

            elapsed += Time.deltaTime;
            yield return null;
        }
        shakeOffset = Vector3.zero;
    }
}
