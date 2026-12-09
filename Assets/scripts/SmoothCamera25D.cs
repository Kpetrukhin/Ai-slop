using UnityEngine;

[RequireComponent(typeof(Camera))]
public class SmoothCamera25D : MonoBehaviour
{
    [Header("Target & Follow")]
    [SerializeField] private Transform target;
    [SerializeField] private Vector3 offset = new Vector3(0f, 10f, -10f);
    [SerializeField] private float smoothTime = 0.25f;

    [Header("Look-Ahead (X Axis)")]
    [SerializeField] private float lookAheadDistance = 2.0f;
    [SerializeField] private float lookAheadSmoothTime = 0.4f;
    [SerializeField] private float moveThreshold = 0.05f;

    [Header("Zoom & Dialogue")]
    [SerializeField] private float defaultOrthoSize = 6.0f;
    [SerializeField] private float zoomSmoothTime = 0.35f;

    private Camera _cam;

    // Внутренние переменные для SmoothDamp
    private Vector3 _currentVelocity;
    private float _currentLookAheadX;
    private float _lookAheadVelocityX;
    private float _zoomVelocity;

    // Отслеживание позиции цели для расчёта скорости без зависимости от Rigidbody/CharacterController
    private Vector3 _lastTargetPosition;
    private bool _hasLastPosition;

    // Состояние диалога
    private bool _isDialogueActive;
    private Transform _dialogueSpeaker;
    private float _targetOrthoSize;

    // Состояние тряски (Screen Shake)
    private float _shakeTimer;
    private float _shakeDuration;
    private float _shakeMagnitude;

    private void Awake()
    {
        _cam = GetComponent<Camera>();
        _cam.orthographic = true;

        _targetOrthoSize = defaultOrthoSize;
        _cam.orthographicSize = defaultOrthoSize;

        if (target != null)
        {
            _lastTargetPosition = target.position;
            _hasLastPosition = true;
        }
    }

    private void LateUpdate()
    {
        Transform activeTarget = (_isDialogueActive && _dialogueSpeaker != null) ? _dialogueSpeaker : target;
        if (activeTarget == null) return;

        float dt = Time.deltaTime;
        if (dt <= 0f) return;

        // 1. Расчёт упреждения (Look-Ahead) по оси X
        float desiredLookAheadX = 0f;
        if (!_isDialogueActive && _hasLastPosition)
        {
            float velocityX = (activeTarget.position.x - _lastTargetPosition.x) / dt;
            if (Mathf.Abs(velocityX) > moveThreshold)
            {
                desiredLookAheadX = Mathf.Sign(velocityX) * lookAheadDistance;
            }
        }
        _lastTargetPosition = activeTarget.position;
        _hasLastPosition = true;

        _currentLookAheadX = Mathf.SmoothDamp(
            _currentLookAheadX,
            desiredLookAheadX,
            ref _lookAheadVelocityX,
            lookAheadSmoothTime
        );

        // 2. Расчёт целевой позиции с учётом смещения и упреждения
        Vector3 desiredPosition = activeTarget.position + offset;
        desiredPosition.x += _currentLookAheadX;

        Vector3 smoothedPosition = Vector3.SmoothDamp(
            transform.position,
            desiredPosition,
            ref _currentVelocity,
            smoothTime
        );

        // 3. Применение тряски (если активна)
        if (_shakeTimer > 0f)
        {
            _shakeTimer -= dt;
            float damper = Mathf.Clamp01(_shakeTimer / _shakeDuration); // Затухание к концу
            Vector2 shakeOffset = Random.insideUnitCircle * (_shakeMagnitude * damper);

            // Смещаем в локальных осях камеры (вправо/вверх), чтобы тряска читалась корректно под любым углом наклона
            smoothedPosition += (transform.right * shakeOffset.x) + (transform.up * shakeOffset.y);
        }

        transform.position = smoothedPosition;

        // 4. Плавное изменение зума (Orthographic Size)
        if (!Mathf.Approximately(_cam.orthographicSize, _targetOrthoSize))
        {
            _cam.orthographicSize = Mathf.SmoothDamp(
                _cam.orthographicSize,
                _targetOrthoSize,
                ref _zoomVelocity,
                zoomSmoothTime
            );
        }
    }

    /// <summary>
    /// Включает или выключает режим диалога с наездом камеры на говорящего.
    /// </summary>
    /// <param name="active">Активен ли диалог</param>
    /// <param name="speaker">Трансформ говорящего персонажа (если null — фокус останется на игроке)</param>
    /// <param name="zoomSize">Целевой orthographicSize при наезде (игнорируется при active == false)</param>
    public void SetDialogueMode(bool active, Transform speaker = null, float zoomSize = 4.0f)
    {
        _isDialogueActive = active;
        _dialogueSpeaker = active ? speaker : null;
        _targetOrthoSize = active ? zoomSize : defaultOrthoSize;
    }

    /// <summary>
    /// Запускает затухающую тряску камеры.
    /// </summary>
    /// <param name="duration">Длительность тряски в секундах</param>
    /// <param name="magnitude">Амплитуда смещения в юнитах</param>
    public void ShakeCamera(float duration, float magnitude)
    {
        if (duration <= 0f || magnitude <= 0f) return;

        _shakeDuration = duration;
        _shakeTimer = duration;
        _shakeMagnitude = magnitude;
    }

    /// <summary>
    /// Позволяет сменить основную цель камеры в рантайме (например, при переключении персонажей).
    /// </summary>
    public void SetTarget(Transform newTarget)
    {
        target = newTarget;
        _hasLastPosition = false;
    }
}
