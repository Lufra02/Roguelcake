using UnityEngine;
using UnityEngine.AI;
using System.Collections;

public abstract class Enemy : MonoBehaviour, IDamageable
{
    [Header("Hit Particle Effect")]
    [SerializeField] private GameObject hitParticlePrefab;
    [SerializeField] private Transform hitParticleSpawnPoint;

    [Header("Hit Flash Effect")]
    [SerializeField] private Renderer[] enemyRenderers;
    [SerializeField] private Material whiteFlashMaterial;
    [SerializeField] private float flashDuration = 0.1f;

    [Header("Hit Knockback")]
    [SerializeField] private float knockbackForce = 3.5f;
    [SerializeField] private float knockbackDuration = 0.12f;
    [SerializeField] private string knockbackAnimState = "Knockback"; 
    [SerializeField] private string knockbackTriggerName = "";          
    private bool isKnockedBack = false;

    [Header("Hit Squash & Stretch")]
    [SerializeField] private Transform squashTarget; // Opcional: si queda vacío, usa transform
    [SerializeField] private Vector3 hitStretchScale = new Vector3(1.18f, 0.82f, 1.18f);
    [SerializeField] private float squashDuration = 0.14f;

    private Coroutine flashCoroutine;
    private Coroutine knockbackCoroutine;
    private Coroutine squashCoroutine;
    private Material[][] originalMaterials; // Guarda los materiales originales de cada pieza
    private Vector3 originalScale;

    [Header("Main Attributes")]
    [SerializeField] protected float maxHealth = 100f;
    [SerializeField] protected float currentHealth;
    [SerializeField] protected float moveSpeed = 3.5f;
    [SerializeField] protected float damage = 1f;
    [SerializeField] protected Transform target;

    [Header("Detection & Attack")]
    [SerializeField] protected float detectionRange = 8f;
    [SerializeField] protected float attackRange = 1f;
    [SerializeField] protected float attackCooldown = 1.7f;   // segundos entre golpes
    [SerializeField] protected GameObject experienceOrbPrefab;
    protected PooledEnemy pooledEnemyComponent;
    [SerializeField] private Animator animator;

    [Header("Attack Hitbox")]
    [SerializeField] protected GameObject attackHitbox;        // hijo con SphereCollider (Is Trigger)
    [SerializeField] protected float hitboxActiveTime = 0.2f;  // cuánto tiempo queda activa la esfera

    private float hitboxTimer;
    private bool hitboxActive;
    private bool hasHitThisAttack;

    // Componentes de navegación y física
    protected NavMeshAgent agent;
    protected Rigidbody enemyRB;
    protected Collider enemyCollider;
    protected bool isDead = false;

    // Ataque
    protected PlayerHealth playerHealth;
    private float attackTimer;

    // Pausa (los hijos solo leen isGamePaused)
    private GameManager gameManager;
    private PlayerManager playerManager;
    protected bool isGamePaused;

    protected virtual void Awake()
    {
        // Busca automáticamente TODOS los renderers que estén en este objeto y sus hijos
        if (enemyRenderers == null || enemyRenderers.Length == 0)
            enemyRenderers = GetComponentsInChildren<Renderer>();

        // Guardamos los materiales originales de forma segura al iniciar
        if (enemyRenderers != null && enemyRenderers.Length > 0)
        {
            originalMaterials = new Material[enemyRenderers.Length][];
            for (int i = 0; i < enemyRenderers.Length; i++)
            {
                if (enemyRenderers[i] != null)
                {
                    originalMaterials[i] = enemyRenderers[i].materials;
                }
            }
        }

        Transform scaleRef = squashTarget != null ? squashTarget : transform;
        originalScale = scaleRef.localScale;

        enemyRB = GetComponent<Rigidbody>();
        enemyCollider = GetComponent<Collider>();
        agent = GetComponent<NavMeshAgent>();
        pooledEnemyComponent = GetComponent<PooledEnemy>();
        animator = GetComponentInChildren<Animator>();
        // Debug.Log(damage);

        if (agent != null)
        {
            agent.speed = moveSpeed;
            agent.stoppingDistance = attackRange;
        }

        currentHealth = maxHealth;
    }

    // ---------------- PAUSA ----------------

    protected virtual void OnEnable()
    {
        gameManager = GameManager.Instance;
        if (gameManager != null)
            gameManager.onChangeGameState += OnChangeGameStateCallback;

        playerManager = PlayerManager.Instance;
    }

    protected virtual void OnDisable()
    {
        DeactivateHitbox();
        if (gameManager != null)
            gameManager.onChangeGameState -= OnChangeGameStateCallback;

        ResetHitJuice();
        isKnockedBack = false;
        isGamePaused = false;
    }

    private void OnChangeGameStateCallback(GameState newState)
    {
        isGamePaused = newState == GameState.Pause;

        IsPausedOrInShop();
    }

    protected bool IsPausedOrInShop()
    {
        if (playerManager == null)
            playerManager = PlayerManager.Instance;

        bool shouldStop = isGamePaused || (playerManager != null && playerManager.isInShop);

        if (agent != null && agent.isActiveAndEnabled && agent.isOnNavMesh)
            agent.isStopped = shouldStop;

        if (animator != null)
            animator.speed = shouldStop ? 0f : 1f;

        Debug.Assert(!shouldStop || agent == null || !agent.isActiveAndEnabled || !agent.isOnNavMesh || agent.isStopped,
            "Un enemigo detenido debe tener su NavMeshAgent detenido.", this);

        return shouldStop;
    }

    // ---------------- UPDATE ----------------

    protected virtual void Update()
    {
        if (IsPausedOrInShop() || isDead || target == null || agent == null)
            return;

        if (attackTimer > 0f)
            attackTimer -= Time.deltaTime;


        UpdateHitbox();

        if (animator != null && !isKnockedBack)
        {
            float distanciaActual = Vector3.Distance(transform.position, target.position);
            if (distanciaActual > attackRange)
            {
                AnimatorStateInfo stateInfo = animator.GetCurrentAnimatorStateInfo(0);
                if (!stateInfo.IsName("Caminar"))
                {
                    animator.Play("Caminar");
                }
            }
        }
        float distance = Vector3.Distance(transform.position, target.position);

        if (distance <= attackRange)
        {
            Attack();
        }
        else if (distance <= detectionRange)
        {
            ChaseTarget();
        }
        else
        {
            Idle();
        }

        if (currentHealth <= 0f && !isDead)
        {
            Die();
        }
    }

    protected virtual void ChaseTarget()
    {
        if (agent.isStopped)
            agent.isStopped = false;

        agent.SetDestination(target.position);
    }

    protected virtual void Idle()
    {
        if (agent.hasPath)
            agent.ResetPath();
    }

    protected virtual void Attack()
    {
        // Se frena y rota hacia el jugador (esto sí ocurre cada frame)
        if (agent.hasPath)
            agent.ResetPath();

        Vector3 direction = (target.position - transform.position).normalized;
        direction.y = 0;
        if (direction.sqrMagnitude > 0.001f)
            transform.forward = direction;

        // El golpe solo se da cuando el cooldown terminó
        if (attackTimer > 0f)
            return;

        attackTimer = attackCooldown;
        PerformAttack();
    }

    // El golpe en sí. Los hijos pueden sobrescribirlo (o dejarlo vacío).
    protected virtual void PerformAttack()
    {
        //ActivateHitbox();

        // Activa la animación de ataque si el Animator existe
        if (animator != null)
        {
            animator.SetTrigger("AttackTrigger");
        }
    }

    public void ActivateHitbox()
    {
        if (attackHitbox == null) return;

        attackHitbox.SetActive(true);
        hasHitThisAttack = false;
        hitboxActive = true;
        hitboxTimer = hitboxActiveTime;
    }

    private void DeactivateHitbox()
    {
        hitboxActive = false;
        if (attackHitbox != null)
            attackHitbox.SetActive(false);
    }

    private void UpdateHitbox()
    {
        if (!hitboxActive) return;

        hitboxTimer -= Time.deltaTime;
        if (hitboxTimer <= 0f)
            DeactivateHitbox();
    }

    // Lo llama EnemyAttackHitbox cuando el trigger toca algo
    public void OnHitboxTouched(Collider other)
    {
        if (!hitboxActive || hasHitThisAttack || isDead || IsPausedOrInShop())
            return;

        PlayerHealth ph = other.GetComponentInParent<PlayerHealth>();
        if (ph == null || !ph.canBeDamaged)
            return;

        var pm = PlayerManager.Instance;
        if (pm != null && pm.isDead)
            return;

        hasHitThisAttack = true;   // un solo golpe por ataque
        // Debug.Log($"<color=red>{name} golpea al jugador con {damage} de daño!</color>");
        ph.TakeDamage(damage, true, transform.position);
        DeactivateHitbox();
    }

    // ---------------- VIDA ----------------

    public void TakeDamage(float amount)
    {
        TakeDamage(amount, null);
    }

    public void TakeDamage(float amount, Vector3? hitSourcePosition)
    {
        if (isDead)
            return;

        print("Fue golpeado por el player");

        amount = Mathf.Max(0f, amount);
        currentHealth -= amount;

        OnDamageTaken(amount, hitSourcePosition);
        if (currentHealth <= 0f)
            Die();
    }

    protected virtual void OnDamageTaken(float damage)
    {
        OnDamageTaken(damage, null);
    }

    protected virtual void OnDamageTaken(float damage, Vector3? hitSourcePosition)
    {
        if (hitParticlePrefab != null)
        {
            Transform spawnPos = hitParticleSpawnPoint != null ? hitParticleSpawnPoint : transform;
            GameObject hitFx = Instantiate(hitParticlePrefab, spawnPos.position, Quaternion.identity);

            ParticleSystem ps = hitFx.GetComponent<ParticleSystem>();
            if (ps != null)
            {
                ps.Stop();
                ps.Play();
            }
            Destroy(hitFx, 2f); // Limpieza automática de memoria
        }

        if (!isDead)
        {
            if (enemyRenderers != null && enemyRenderers.Length > 0)
            {
                if (flashCoroutine != null)
                    StopCoroutine(flashCoroutine);

                flashCoroutine = StartCoroutine(FlashRoutine());
            }

            if (knockbackForce > 0f && knockbackDuration > 0f)
            {
                if (knockbackCoroutine != null)
                    StopCoroutine(knockbackCoroutine);

                knockbackCoroutine = StartCoroutine(KnockbackRoutine(hitSourcePosition));
            }

            if (squashDuration > 0f)
            {
                if (squashCoroutine != null)
                    StopCoroutine(squashCoroutine);

                squashCoroutine = StartCoroutine(SquashAndStretchRoutine());
            }
        }
    }

    protected virtual void Die()
    {
        DeactivateHitbox();
        isDead = true;
        currentHealth = 0f;

        ResetHitJuice();

        // Restauramos materiales originales al morir para evitar bugs visuales en el pool
        if (enemyRenderers != null && originalMaterials != null)
        {
            for (int i = 0; i < enemyRenderers.Length; i++)
            {
                if (enemyRenderers[i] != null && i < originalMaterials.Length)
                {
                    enemyRenderers[i].materials = originalMaterials[i];
                    enemyRenderers[i].enabled = true;
                }
            }
        }

        if (agent != null && agent.enabled)
            agent.enabled = false;

        if (enemyCollider != null)
            enemyCollider.enabled = false;

        this.enabled = false;
        OnDeath();
    }

    public virtual void Initialize(GameObject xpPrefab, Transform playerTarget)
    {
        experienceOrbPrefab = xpPrefab;
        target = playerTarget;
        playerHealth = playerTarget != null ? playerTarget.GetComponent<PlayerHealth>() : null;

        isDead = false;
        currentHealth = maxHealth;
        attackTimer = 0f;
        DeactivateHitbox();
        this.enabled = true;

        ResetHitJuice();

        // Restauramos renderers y materiales al inicializar (indispensable para Object Pooling)
        if (enemyRenderers != null && originalMaterials != null)
        {
            for (int i = 0; i < enemyRenderers.Length; i++)
            {
                if (enemyRenderers[i] != null && i < originalMaterials.Length)
                {
                    enemyRenderers[i].materials = originalMaterials[i];
                    enemyRenderers[i].enabled = true;
                }
            }
        }

        if (enemyCollider != null)
            enemyCollider.enabled = true;

        if (agent != null)
        {
            agent.enabled = true;
            agent.isStopped = false;
        }
    }

    protected virtual void OnDeath()
    {
        Instantiate(experienceOrbPrefab, transform.position, Quaternion.identity);
        pooledEnemyComponent?.Die();
    }

    public void Teleport(Vector3 position)
    {
        if (agent != null && agent.isActiveAndEnabled)
            agent.Warp(position);
        else
            transform.position = position;

        if (enemyRB != null)
        {
            enemyRB.linearVelocity = Vector3.zero;     // en Unity 2022 o anterior: enemyRB.velocity
            enemyRB.angularVelocity = Vector3.zero;
        }
    }

    private void ResetHitJuice()
    {
        if (flashCoroutine != null)
        {
            StopCoroutine(flashCoroutine);
            flashCoroutine = null;
        }

        if (knockbackCoroutine != null)
        {
            StopCoroutine(knockbackCoroutine);
            knockbackCoroutine = null;
        }

        if (squashCoroutine != null)
        {
            StopCoroutine(squashCoroutine);
            squashCoroutine = null;
        }

        Transform scaleRef = squashTarget != null ? squashTarget : transform;
        scaleRef.localScale = originalScale;
    }

    private IEnumerator KnockbackRoutine(Vector3? hitSourcePosition)
    {
        Vector3 dir;
        if (hitSourcePosition.HasValue)
        {
            dir = transform.position - hitSourcePosition.Value;
            dir.y = 0f;
        }
        else
        {
            dir = -transform.forward;
            dir.y = 0f;
        }

        if (dir.sqrMagnitude <= 0.0001f)
            dir = -transform.forward;

        dir.Normalize();

        bool wasAgentStopped = false;
        if (agent != null && agent.isActiveAndEnabled && agent.isOnNavMesh)
        {
            wasAgentStopped = agent.isStopped;
            agent.isStopped = true;
        }

        float elapsed = 0f;

        isKnockedBack = true;

        if (animator != null && !IsPausedOrInShop() && !isDead)
        {
            if (!string.IsNullOrEmpty(knockbackTriggerName))
                animator.SetTrigger(knockbackTriggerName);
            else if (!string.IsNullOrEmpty(knockbackAnimState))
                animator.Play(knockbackAnimState);
        }
        while (elapsed < knockbackDuration)
        {
            if (!IsPausedOrInShop() && !isDead)
            {
                float dt = Time.deltaTime;
                // Decae suavemente la fuerza del empujón durante la duración
                float strength = 1f - (elapsed / knockbackDuration);
                Vector3 step = dir * (knockbackForce * strength * dt);

                if (agent != null && agent.isActiveAndEnabled && agent.isOnNavMesh)
                {
                    agent.Move(step);
                }
                else if (enemyRB != null && !enemyRB.isKinematic)
                {
                    enemyRB.MovePosition(enemyRB.position + step);
                }
                else
                {
                    transform.position += step;
                }

                elapsed += dt;
            }
            yield return null;
        }

        if (agent != null && agent.isActiveAndEnabled && agent.isOnNavMesh && !isDead)
        {
            agent.isStopped = wasAgentStopped;
        }
        isKnockedBack = false;
        knockbackCoroutine = null;
    }

    private IEnumerator SquashAndStretchRoutine()
    {
        Transform scaleRef = squashTarget != null ? squashTarget : transform;
        Vector3 targetScale = new Vector3(
            originalScale.x * hitStretchScale.x,
            originalScale.y * hitStretchScale.y,
            originalScale.z * hitStretchScale.z
        );

        float halfDuration = squashDuration * 0.5f;
        float elapsed = 0f;

        // Ida hacia el squash/stretch
        while (elapsed < halfDuration)
        {
            if (!IsPausedOrInShop() && !isDead)
            {
                elapsed += Time.deltaTime;
                float t = Mathf.Clamp01(elapsed / halfDuration);
                scaleRef.localScale = Vector3.Lerp(originalScale, targetScale, t);
            }
            yield return null;
        }

        // Regreso suave a la escala original
        elapsed = 0f;
        while (elapsed < halfDuration)
        {
            if (!IsPausedOrInShop() && !isDead)
            {
                elapsed += Time.deltaTime;
                float t = Mathf.Clamp01(elapsed / halfDuration);
                scaleRef.localScale = Vector3.Lerp(targetScale, originalScale, t);
            }
            yield return null;
        }

        scaleRef.localScale = originalScale;
        squashCoroutine = null;
    }

    private IEnumerator FlashRoutine()
    {
        // Si no asignaste un material blanco en el Inspector, salimos para evitar errores
        if (whiteFlashMaterial == null) yield break;

        // 1. Cambiamos todos los materiales de las piezas al material blanco
        foreach (var rend in enemyRenderers)
        {
            if (rend != null)
            {
                rend.enabled = true;
                Material[] whiteMats = new Material[rend.materials.Length];
                for (int i = 0; i < whiteMats.Length; i++)
                {
                    whiteMats[i] = whiteFlashMaterial; // Reemplaza por el blanco
                }
                rend.materials = whiteMats;
            }
        }

        // 2. Esperamos el tiempo del destello
        yield return new WaitForSeconds(flashDuration);

        // 3. Restauramos los materiales originales exactos
        if (!isDead && enemyRenderers != null)
        {
            for (int i = 0; i < enemyRenderers.Length; i++)
            {
                if (enemyRenderers[i] != null && originalMaterials != null && i < originalMaterials.Length)
                {
                    enemyRenderers[i].materials = originalMaterials[i];
                }
            }
        }
    }
}